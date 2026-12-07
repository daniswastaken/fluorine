using System;
using System.Collections.Generic;
using HarmonyLib;
using SFS.Audio;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.World;
using UnityEngine;
using SfsSound = SFS.Audio.Sound;
using UnityObject = UnityEngine.Object;

namespace Fluorine
{
    /// <summary>
    /// Prevents RCS thrusters (especially multi-stacked blueprints) from starving Unity's FMOD
    /// virtual/real audio channels and muting NASA Chatter, engines, music, and UI sounds.
    /// Assigns strict FMOD voice priorities and caps concurrent RCS AudioSource playback.
    /// </summary>
    [HarmonyPatch]
    internal static class RcsAudioProtector
    {
        private const int MusicAndUiPriority = 16;
        private const int EnginePriority = 32;
        private const int Effect3DPriority = 64;
        private const int RcsPriority = 240;

        private struct OrigAudioState
        {
            public bool PlayOnAwake;
            public bool Enabled;
            public bool Mute;
            public int Priority;
        }

        private struct ClusterKey : IEquatable<ClusterKey>
        {
            public int X;
            public int Y;
            public int RotBucket;

            public bool Equals(ClusterKey other) => X == other.X && Y == other.Y && RotBucket == other.RotBucket;
            public override bool Equals(object obj) => obj is ClusterKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = X;
                    h = (h * 397) ^ Y;
                    h = (h * 397) ^ RotBucket;
                    return h;
                }
            }
        }

        private static readonly AccessTools.FieldRef<PlayingSoundEffect3D, Tuple<SfsSound, AudioSource>[]> Playing3DSourcesRef =
            AccessTools.FieldRefAccess<PlayingSoundEffect3D, Tuple<SfsSound, AudioSource>[]>("sources");

        private static readonly HashSet<AudioSource> SuppressedRcsSources = new HashSet<AudioSource>();
        private static readonly HashSet<AudioSource> AllowedRcsSources = new HashSet<AudioSource>();
        private static readonly Dictionary<AudioSource, OrigAudioState> OriginalStates =
            new Dictionary<AudioSource, OrigAudioState>();

        private static readonly List<AudioSource> ScratchSourceList = new List<AudioSource>(32);
        private static readonly List<AudioSource> ActivePlaying3DRcsSources = new List<AudioSource>(32);
        private static readonly HashSet<AudioSource> ScratchModuleSources = new HashSet<AudioSource>();

        public static void ApplyToAllActiveRockets()
        {
            if (GameManager.main == null || GameManager.main.rockets == null)
            {
                return;
            }

            List<Rocket> rockets = GameManager.main.rockets;
            for (int i = 0; i < rockets.Count; i++)
            {
                ApplyToRocket(rockets[i]);
            }
        }

        public static void ApplyToAllMusicPlayers()
        {
            bool enabled = Main.Settings == null || Main.Settings.PreventRcsAudioMuting;
            MusicPlaylistPlayer[] players = UnityObject.FindObjectsByType<MusicPlaylistPlayer>(FindObjectsSortMode.None);
            for (int i = 0; i < players.Length; i++)
            {
                MusicPlaylistPlayer mp = players[i];
                if (mp != null && mp.source != null)
                {
                    mp.source.priority = enabled ? MusicAndUiPriority : 128;
                }
            }
        }

        public static void ApplyToRocket(Rocket rocket)
        {
            if (rocket == null || rocket.partHolder == null)
            {
                return;
            }

            RcsModule[] modules = rocket.partHolder.GetModules<RcsModule>();
            if (modules == null || modules.Length == 0)
            {
                return;
            }

            PruneDeadSources();

            bool fixEnabled = Main.Settings == null || Main.Settings.PreventRcsAudioMuting;
            if (!fixEnabled)
            {
                for (int i = 0; i < modules.Length; i++)
                {
                    RcsModule rcs = modules[i];
                    if (rcs == null)
                    {
                        continue;
                    }

                    ScratchModuleSources.Clear();
                    CollectRcsAudioSources(rcs, ScratchModuleSources);
                    foreach (AudioSource src in ScratchModuleSources)
                    {
                        RestoreSource(src);
                        SuppressedRcsSources.Remove(src);
                        AllowedRcsSources.Remove(src);
                    }
                }
                return;
            }

            int maxBlocks = Main.Settings != null ? Mathf.Clamp(Main.Settings.MaxConcurrentRcsVoices, 1, 16) : 4;
            int maxActiveSources = maxBlocks * 2;

            bool[] allowedModule = new bool[modules.Length];
            int allowedBlockCount = 0;

            Matrix4x4 invRoot = rocket.transform.worldToLocalMatrix;
            HashSet<ClusterKey> seenClusters = new HashSet<ClusterKey>();

            // Pass 1: Keep 1 audible RCS module per spatial/orientation cluster first so directional feedback feels natural.
            for (int i = 0; i < modules.Length && allowedBlockCount < maxBlocks; i++)
            {
                RcsModule rcs = modules[i];
                if (rcs == null)
                {
                    continue;
                }

                Vector3 localPos = invRoot.MultiplyPoint3x4(rcs.transform.position);
                ClusterKey key = new ClusterKey
                {
                    X = Mathf.RoundToInt(localPos.x * 2f),
                    Y = Mathf.RoundToInt(localPos.y * 2f),
                    RotBucket = Mathf.RoundToInt(Mathf.Repeat(rcs.transform.localEulerAngles.z, 360f) / 45f)
                };

                if (seenClusters.Add(key))
                {
                    allowedModule[i] = true;
                    allowedBlockCount++;
                }
            }

            // Pass 2: If fewer distinct clusters than maxBlocks, fill remaining budget up to maxBlocks.
            for (int i = 0; i < modules.Length && allowedBlockCount < maxBlocks; i++)
            {
                if (modules[i] != null && !allowedModule[i])
                {
                    allowedModule[i] = true;
                    allowedBlockCount++;
                }
            }

            int allowedSourcesCount = 0;
            for (int i = 0; i < modules.Length; i++)
            {
                RcsModule rcs = modules[i];
                if (rcs == null)
                {
                    continue;
                }

                ScratchModuleSources.Clear();
                CollectRcsAudioSources(rcs, ScratchModuleSources);

                bool keepBlockAudible = allowedModule[i];
                foreach (AudioSource src in ScratchModuleSources)
                {
                    if (src == null)
                    {
                        continue;
                    }

                    RecordOriginalStateOnce(src);

                    if (keepBlockAudible && allowedSourcesCount < maxActiveSources)
                    {
                        RestoreSource(src);
                        src.priority = RcsPriority;
                        AllowedRcsSources.Add(src);
                        SuppressedRcsSources.Remove(src);
                        allowedSourcesCount++;
                    }
                    else
                    {
                        src.playOnAwake = false;
                        if (src.isPlaying)
                        {
                            src.Stop();
                        }
                        src.mute = true;
                        src.volume = 0f;
                        src.enabled = false;
                        SuppressedRcsSources.Add(src);
                        AllowedRcsSources.Remove(src);
                    }
                }
            }
        }

        private static void CollectRcsAudioSources(RcsModule rcs, HashSet<AudioSource> output)
        {
            AudioSource[] direct = rcs.GetComponentsInChildren<AudioSource>(true);
            for (int i = 0; i < direct.Length; i++)
            {
                if (direct[i] != null)
                {
                    output.Add(direct[i]);
                }
            }

            if (rcs.thrusters == null)
            {
                return;
            }

            for (int t = 0; t < rcs.thrusters.Count; t++)
            {
                RcsModule.Thruster thruster = rcs.thrusters[t];
                if (thruster == null || thruster.effect == null || thruster.effect.animationElements == null)
                {
                    continue;
                }

                MoveData[] elements = thruster.effect.animationElements;
                for (int e = 0; e < elements.Length; e++)
                {
                    MoveData md = elements[e];
                    if (md == null)
                    {
                        continue;
                    }

                    if (md.audioSource != null)
                    {
                        output.Add(md.audioSource);
                    }

                    if (md.transform != null)
                    {
                        AudioSource childSrc = md.transform.GetComponent<AudioSource>();
                        if (childSrc != null)
                        {
                            output.Add(childSrc);
                        }
                    }
                }
            }
        }

        private static void RecordOriginalStateOnce(AudioSource src)
        {
            if (src != null && !OriginalStates.ContainsKey(src))
            {
                OriginalStates[src] = new OrigAudioState
                {
                    PlayOnAwake = src.playOnAwake,
                    Enabled = src.enabled,
                    Mute = src.mute,
                    Priority = src.priority
                };
            }
        }

        private static void RestoreSource(AudioSource src)
        {
            if (src == null)
            {
                return;
            }

            if (OriginalStates.TryGetValue(src, out OrigAudioState orig))
            {
                src.playOnAwake = orig.PlayOnAwake;
                src.enabled = orig.Enabled;
                src.mute = orig.Mute;
                src.priority = orig.Priority;
            }
            else
            {
                src.mute = false;
                src.enabled = true;
            }
        }

        private static void PruneDeadSources()
        {
            PruneSet(SuppressedRcsSources);
            PruneSet(AllowedRcsSources);

            if (OriginalStates.Count > 1024)
            {
                ScratchSourceList.Clear();
                foreach (KeyValuePair<AudioSource, OrigAudioState> kvp in OriginalStates)
                {
                    if (kvp.Key == null)
                    {
                        ScratchSourceList.Add(kvp.Key);
                    }
                }
                for (int i = 0; i < ScratchSourceList.Count; i++)
                {
                    OriginalStates.Remove(ScratchSourceList[i]);
                }
            }
        }

        private static void PruneSet(HashSet<AudioSource> set)
        {
            if (set.Count == 0)
            {
                return;
            }

            ScratchSourceList.Clear();
            foreach (AudioSource src in set)
            {
                if (src == null)
                {
                    ScratchSourceList.Add(src);
                }
            }
            for (int i = 0; i < ScratchSourceList.Count; i++)
            {
                set.Remove(ScratchSourceList[i]);
            }
        }

        [HarmonyPatch(typeof(Rocket), nameof(Rocket.SetParts), new[] { typeof(Part[]) })]
        [HarmonyPostfix]
        private static void Rocket_SetParts_Postfix(Rocket __instance)
        {
            ApplyToRocket(__instance);
        }

        [HarmonyPatch(typeof(RcsModule), "Start")]
        [HarmonyPostfix]
        private static void RcsModule_Start_Postfix(RcsModule __instance)
        {
            if (__instance != null && __instance.Rocket != null)
            {
                ApplyToRocket(__instance.Rocket);
            }
        }

        [HarmonyPatch(typeof(Part), nameof(Part.DestroyPart), new[] { typeof(bool), typeof(bool), typeof(DestructionReason) })]
        [HarmonyPostfix]
        private static void Part_DestroyPart_Postfix(Part __instance)
        {
            if (__instance != null && __instance.Rocket != null && __instance.HasModule<RcsModule>())
            {
                ApplyToRocket(__instance.Rocket);
            }
        }

        [HarmonyPatch(typeof(MoveModule), "ApplyAnimation")]
        [HarmonyPostfix]
        private static void MoveModule_ApplyAnimation_Postfix(MoveModule __instance)
        {
            if (Main.Settings != null && !Main.Settings.PreventRcsAudioMuting)
            {
                return;
            }

            if ((SuppressedRcsSources.Count == 0 && AllowedRcsSources.Count == 0) ||
                __instance == null ||
                __instance.animationElements == null)
            {
                return;
            }

            MoveData[] elements = __instance.animationElements;
            for (int i = 0; i < elements.Length; i++)
            {
                MoveData md = elements[i];
                if (md == null)
                {
                    continue;
                }

                AudioSource src = null;
                if (md.type == MoveData.Type.SoundVolume)
                {
                    src = md.audioSource;
                }
                else if (md.type == MoveData.Type.Active && md.transform != null)
                {
                    src = md.transform.GetComponent<AudioSource>();
                }

                if (src == null)
                {
                    continue;
                }

                if (SuppressedRcsSources.Contains(src))
                {
                    src.playOnAwake = false;
                    src.mute = true;
                    src.volume = 0f;
                    if (src.isPlaying)
                    {
                        src.Stop();
                    }
                    if (src.enabled)
                    {
                        src.enabled = false;
                    }
                }
                else if (AllowedRcsSources.Contains(src))
                {
                    src.priority = RcsPriority;
                }
            }
        }

        [HarmonyPatch(typeof(SoundPlayer), nameof(SoundPlayer.PlaySound_3D), new[] { typeof(SoundEffect), typeof(Transform), typeof(float), typeof(bool) })]
        [HarmonyPostfix]
        private static void SoundPlayer_PlaySound_3D_Postfix(Transform holder, PlayingSoundEffect3D __result)
        {
            if (__result == null || (Main.Settings != null && !Main.Settings.PreventRcsAudioMuting))
            {
                return;
            }

            Tuple<SfsSound, AudioSource>[] tuples = Playing3DSourcesRef(__result);
            if (tuples == null)
            {
                return;
            }

            bool isRcs = holder != null && holder.GetComponentInParent<RcsModule>() != null;
            if (!isRcs)
            {
                bool isEngine = holder != null &&
                                (holder.GetComponentInParent<EngineModule>() != null ||
                                 holder.GetComponentInParent<BoosterModule>() != null);
                int prio = isEngine ? EnginePriority : Effect3DPriority;
                for (int i = 0; i < tuples.Length; i++)
                {
                    AudioSource src = tuples[i]?.Item2;
                    if (src != null)
                    {
                        src.priority = prio;
                    }
                }
                return;
            }

            int maxVoices = Main.Settings != null ? Mathf.Clamp(Main.Settings.MaxConcurrentRcsVoices, 1, 16) : 4;
            for (int i = ActivePlaying3DRcsSources.Count - 1; i >= 0; i--)
            {
                AudioSource prev = ActivePlaying3DRcsSources[i];
                if (prev == null || !prev.isPlaying)
                {
                    ActivePlaying3DRcsSources.RemoveAt(i);
                }
            }

            for (int i = 0; i < tuples.Length; i++)
            {
                AudioSource src = tuples[i]?.Item2;
                if (src == null)
                {
                    continue;
                }

                if (ActivePlaying3DRcsSources.Count >= maxVoices)
                {
                    src.Stop();
                    src.mute = true;
                    src.volume = 0f;
                    src.enabled = false;
                }
                else
                {
                    src.priority = RcsPriority;
                    ActivePlaying3DRcsSources.Add(src);
                }
            }
        }

        [HarmonyPatch(typeof(SoundPlayer), "GetFreeSource")]
        [HarmonyPostfix]
        private static void SoundPlayer_GetFreeSource_Postfix(AudioSource __result)
        {
            if (__result != null && (Main.Settings == null || Main.Settings.PreventRcsAudioMuting))
            {
                __result.priority = MusicAndUiPriority;
            }
        }

        [HarmonyPatch(typeof(MusicPlaylistPlayer), "PlayTrack", new[] { typeof(int) })]
        [HarmonyPostfix]
        private static void MusicPlaylistPlayer_PlayTrack_Postfix(MusicPlaylistPlayer __instance)
        {
            if (__instance != null &&
                __instance.source != null &&
                (Main.Settings == null || Main.Settings.PreventRcsAudioMuting))
            {
                __instance.source.priority = MusicAndUiPriority;
            }
        }
    }
}
