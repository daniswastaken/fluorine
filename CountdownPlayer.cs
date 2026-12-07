using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ModLoader.Helpers;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;
using UnityObject = UnityEngine.Object;

namespace Fluorine
{
    public enum CountdownState
    {
        Idle,
        Loading,
        PreAudioHold,
        Playing
    }

    public sealed class CountdownManifest
    {
        [JsonProperty("version")]
        public int Version { get; set; } = 1;

        [JsonProperty("clips")]
        public List<CountdownManifestEntry> Clips { get; set; } = new List<CountdownManifestEntry>();
    }

    public sealed class CountdownManifestEntry
    {
        [JsonProperty("file")]
        public string File { get; set; } = string.Empty;

        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;

        [JsonProperty("tZeroSeconds")]
        public float TZeroSeconds { get; set; } = -1f;

        [JsonProperty("endSeconds")]
        public float EndSeconds { get; set; } = -1f;

        [JsonProperty("source")]
        public string Source { get; set; } = string.Empty;
    }

    public sealed class CountdownClipInfo
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public float TZeroSeconds { get; set; } = -1f;
        public float EndSeconds { get; set; } = -1f;
    }

    /// <summary>
    /// Manages real-life NASA liftoff countdown clips, duration-matched T-minus seeking,
    /// anti-repeat variation cycling, and hold/resume coordination with ChatterPlayer.
    /// </summary>
    public class CountdownPlayer : MonoBehaviour
    {
        private const string ManifestFileName = "countdowns.json";

        private static readonly Dictionary<string, AudioType> SupportedExtensions =
            new Dictionary<string, AudioType>(StringComparer.OrdinalIgnoreCase)
            {
                { ".mp3", AudioType.MPEG },
                { ".ogg", AudioType.OGGVORBIS },
                { ".wav", AudioType.WAV },
                { ".aiff", AudioType.AIFF },
                { ".aif", AudioType.AIFF }
            };

        private readonly List<CountdownClipInfo> _allClips = new List<CountdownClipInfo>();
        private readonly List<CountdownClipInfo> _shuffledBag = new List<CountdownClipInfo>();
        private readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();
        private readonly byte[] _rngBuffer = new byte[4];

        private FluorineSettings _settings;
        private ChatterPlayer _chatterPlayer;
        private string _modFolder;
        private AudioSource _audioSource;
        private UnityWebRequest _activeRequest;
        private AudioClip _currentClip;
        private Coroutine _countdownCoroutine;

        private bool _inWorldScene;
        private int _generation;
        private string _lastPlayedFile = string.Empty;

        public CountdownState State { get; private set; } = CountdownState.Idle;
        public bool IsActive => State != CountdownState.Idle;
        public int ClipCount => _allClips.Count;
        public string CurrentMissionTitle { get; private set; } = string.Empty;
        public float CurrentMissionTime { get; private set; }
        public int ConfiguredDurationSeconds => _settings != null ? _settings.CountdownDurationSeconds : 15;
        public IReadOnlyList<CountdownClipInfo> AllClips => _allClips;

        public event Action OnStateChanged;

        public void Initialize(FluorineSettings settings, ChatterPlayer chatterPlayer, string modFolder)
        {
            _settings = settings ?? new FluorineSettings();
            _chatterPlayer = chatterPlayer;
            _modFolder = modFolder;
            _lastPlayedFile = _settings.LastCountdownClip ?? string.Empty;

            _audioSource = gameObject.AddComponent<AudioSource>();
            _audioSource.playOnAwake = false;
            _audioSource.loop = false;
            _audioSource.spatialBlend = 0f;
            _audioSource.dopplerLevel = 0f;
            _audioSource.ignoreListenerVolume = true;
            _audioSource.ignoreListenerPause = true;
            _audioSource.bypassEffects = true;
            _audioSource.bypassListenerEffects = true;
            _audioSource.bypassReverbZones = true;
            _audioSource.priority = 0;
            _audioSource.volume = _settings.Volume;

            ReloadCountdowns();

            SceneHelper.OnWorldSceneLoaded += OnWorldSceneLoaded;
            SceneHelper.OnWorldSceneUnloaded += OnWorldSceneUnloaded;
        }

        private void OnDestroy()
        {
            SceneHelper.OnWorldSceneLoaded -= OnWorldSceneLoaded;
            SceneHelper.OnWorldSceneUnloaded -= OnWorldSceneUnloaded;
            StopCountdownInternal(releaseChatter: false);
            _rng.Dispose();
        }

        private void OnApplicationQuit()
        {
            StopCountdownInternal(releaseChatter: false);
        }

        private void OnWorldSceneLoaded()
        {
            _inWorldScene = true;
        }

        private void OnWorldSceneUnloaded()
        {
            _inWorldScene = false;
            StopCountdownInternal(releaseChatter: false);
        }

        /// <summary>
        /// Reloads countdowns.json and scans the Countdowns directory for real-life NASA launch clips.
        /// </summary>
        public void ReloadCountdowns()
        {
            _allClips.Clear();
            _shuffledBag.Clear();

            string folder = _settings.ResolveCountdownFolder(_modFolder);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                Debug.LogWarning($"[Fluorine] Countdown folder does not exist: '{folder}'");
                OnStateChanged?.Invoke();
                return;
            }

            HashSet<string> knownFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string manifestPath = Path.Combine(folder, ManifestFileName);
            if (File.Exists(manifestPath))
            {
                try
                {
                    string json = File.ReadAllText(manifestPath);
                    CountdownManifest manifest = JsonConvert.DeserializeObject<CountdownManifest>(json);
                    if (manifest?.Clips != null)
                    {
                        foreach (CountdownManifestEntry entry in manifest.Clips)
                        {
                            if (entry == null || string.IsNullOrWhiteSpace(entry.File))
                            {
                                continue;
                            }

                            string fullPath = Path.Combine(folder, entry.File);
                            string ext = Path.GetExtension(fullPath) ?? string.Empty;
                            if (!File.Exists(fullPath) || !SupportedExtensions.ContainsKey(ext))
                            {
                                continue;
                            }

                            string fileName = Path.GetFileName(fullPath);
                            if (!knownFiles.Add(fileName))
                            {
                                continue;
                            }

                            string title = string.IsNullOrWhiteSpace(entry.Title)
                                ? Path.GetFileNameWithoutExtension(fileName)
                                : entry.Title.Trim();

                            _allClips.Add(new CountdownClipInfo
                            {
                                FilePath = fullPath,
                                FileName = fileName,
                                Title = title,
                                TZeroSeconds = entry.TZeroSeconds,
                                EndSeconds = entry.EndSeconds
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[Fluorine] Failed to parse '{manifestPath}': {ex.Message}");
                }
            }

            try
            {
                string[] files = Directory.GetFiles(folder);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    string ext = Path.GetExtension(file) ?? string.Empty;
                    if (!SupportedExtensions.ContainsKey(ext))
                    {
                        continue;
                    }

                    string fileName = Path.GetFileName(file);
                    if (!knownFiles.Add(fileName))
                    {
                        continue;
                    }

                    _allClips.Add(new CountdownClipInfo
                    {
                        FilePath = file,
                        FileName = fileName,
                        Title = Path.GetFileNameWithoutExtension(fileName),
                        TZeroSeconds = -1f,
                        EndSeconds = -1f
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Fluorine] Failed to scan countdown folder '{folder}': {ex.Message}");
            }

            if (_allClips.Count > 0)
            {
                RefillShuffledBag();
            }

            Debug.Log($"[Fluorine] Loaded {_allClips.Count} liftoff countdown clip(s) from '{folder}'.");
            OnStateChanged?.Invoke();
        }

        /// <summary>
        /// Sets the configured countdown duration in seconds [1..3600] and saves settings.
        /// </summary>
        public void SetDurationSeconds(int seconds)
        {
            int clamped = Mathf.Clamp(seconds, 1, 3600);
            _settings.CountdownDurationSeconds = clamped;
            _settings.Save(_modFolder);
            OnStateChanged?.Invoke();
        }

        /// <summary>
        /// Starts a liftoff countdown sequence, holding background NASA Chatter until liftoff commentary completes.
        /// </summary>
        public bool StartCountdown(int? overrideSeconds = null)
        {
            if (!_inWorldScene)
            {
                Debug.LogWarning("[Fluorine] Countdown can only be triggered in World/Flight mode.");
                return false;
            }

            if (_allClips.Count == 0)
            {
                ReloadCountdowns();
            }

            if (_allClips.Count == 0)
            {
                Debug.LogWarning("[Fluorine] No countdown audio clips found in Countdowns folder.");
                OnStateChanged?.Invoke();
                return false;
            }

            if (IsActive)
            {
                StopCountdownInternal(releaseChatter: false);
            }

            int requestedSeconds = Mathf.Clamp(overrideSeconds ?? _settings.CountdownDurationSeconds, 1, 3600);
            _chatterPlayer?.HoldForCountdown();

            CountdownClipInfo chosen = PickNextClip(requestedSeconds);
            CurrentMissionTitle = chosen.Title;
            CurrentMissionTime = -requestedSeconds;
            State = CountdownState.Loading;
            OnStateChanged?.Invoke();

            unchecked { _generation++; }
            _countdownCoroutine = StartCoroutine(RunCountdownCoroutine(chosen, requestedSeconds, _generation));
            Debug.Log($"[Fluorine] Starting T-{requestedSeconds}s countdown using '{chosen.Title}' ({chosen.FileName}).");
            return true;
        }

        /// <summary>
        /// Aborts any active liftoff countdown and smoothly resumes held NASA Chatter.
        /// </summary>
        public void CancelCountdown()
        {
            if (!IsActive)
            {
                _chatterPlayer?.ReleaseFromCountdown();
                return;
            }

            Debug.Log("[Fluorine] Countdown aborted by player; resuming background chatter.");
            StopCountdownInternal(releaseChatter: true);
        }

        public string GetStatusSummary()
        {
            string mission = string.IsNullOrEmpty(CurrentMissionTitle) ? "None" : CurrentMissionTitle;
            return $"[Fluorine Countdown] State={State}, Configured=T-{ConfiguredDurationSeconds}s, " +
                   $"Mission='{mission}', T={FormatMissionTime(CurrentMissionTime)}, Clips={_allClips.Count}";
        }

        public string GetClipListSummary()
        {
            if (_allClips.Count == 0)
            {
                return "[Fluorine Countdown] No clips loaded.";
            }

            StringBuilder sb = new StringBuilder();
            sb.Append($"[Fluorine Countdown] {_allClips.Count} clip(s):");
            for (int i = 0; i < _allClips.Count; i++)
            {
                CountdownClipInfo clip = _allClips[i];
                string pre = clip.TZeroSeconds > 0f ? $"T-{Mathf.RoundToInt(clip.TZeroSeconds)}s" : "custom";
                sb.Append($" [{i + 1}] {clip.Title} ({pre})");
            }
            return sb.ToString();
        }

        private CountdownClipInfo PickNextClip(int requestedSeconds)
        {
            if (_allClips.Count == 1)
            {
                CountdownClipInfo single = _allClips[0];
                _lastPlayedFile = single.FileName;
                _settings.LastCountdownClip = single.FileName;
                _settings.Save(_modFolder);
                return single;
            }

            // Determine whether any loaded clip covers the full requested T-minus duration.
            float maxKnownTZero = 0f;
            bool hasCoveringClip = false;
            for (int i = 0; i < _allClips.Count; i++)
            {
                float t0 = _allClips[i].TZeroSeconds;
                if (t0 > maxKnownTZero)
                {
                    maxKnownTZero = t0;
                }
                if (t0 < 0f || t0 >= requestedSeconds - 0.5f)
                {
                    hasCoveringClip = true;
                }
            }

            CountdownClipInfo picked = FindInBag(requestedSeconds, hasCoveringClip, maxKnownTZero, avoidLast: true);
            if (picked == null)
            {
                RefillShuffledBag();
                picked = FindInBag(requestedSeconds, hasCoveringClip, maxKnownTZero, avoidLast: true)
                    ?? FindInBag(requestedSeconds, hasCoveringClip, maxKnownTZero, avoidLast: false);
            }

            if (picked == null)
            {
                int idx = NextRandomInt(_allClips.Count);
                picked = _allClips[idx];
            }

            _lastPlayedFile = picked.FileName;
            _settings.LastCountdownClip = picked.FileName;
            _settings.Save(_modFolder);
            return picked;
        }

        private CountdownClipInfo FindInBag(int requestedSeconds, bool hasCoveringClip, float maxKnownTZero, bool avoidLast)
        {
            for (int i = 0; i < _shuffledBag.Count; i++)
            {
                CountdownClipInfo candidate = _shuffledBag[i];
                if (avoidLast && string.Equals(candidate.FileName, _lastPlayedFile, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (hasCoveringClip)
                {
                    if (candidate.TZeroSeconds < 0f || candidate.TZeroSeconds >= requestedSeconds - 0.5f)
                    {
                        _shuffledBag.RemoveAt(i);
                        return candidate;
                    }
                }
                else
                {
                    // Requested duration exceeds all clip lead-ins; prefer the longest tier of clips.
                    if (maxKnownTZero <= 0f || candidate.TZeroSeconds >= maxKnownTZero - 15f)
                    {
                        _shuffledBag.RemoveAt(i);
                        return candidate;
                    }
                }
            }

            return null;
        }

        private void RefillShuffledBag()
        {
            _shuffledBag.Clear();
            _shuffledBag.AddRange(_allClips);
            if (_shuffledBag.Count <= 1)
            {
                return;
            }

            for (int i = _shuffledBag.Count - 1; i > 0; i--)
            {
                int j = NextRandomInt(i + 1);
                CountdownClipInfo tmp = _shuffledBag[i];
                _shuffledBag[i] = _shuffledBag[j];
                _shuffledBag[j] = tmp;
            }

            string avoid = !string.IsNullOrEmpty(_lastPlayedFile) ? _lastPlayedFile : _settings.LastCountdownClip;
            if (!string.IsNullOrEmpty(avoid) &&
                string.Equals(_shuffledBag[0].FileName, avoid, StringComparison.OrdinalIgnoreCase))
            {
                int swapIdx = NextRandomInt(_shuffledBag.Count - 1) + 1;
                CountdownClipInfo tmp = _shuffledBag[0];
                _shuffledBag[0] = _shuffledBag[swapIdx];
                _shuffledBag[swapIdx] = tmp;
            }
        }

        private int NextRandomInt(int maxExclusive)
        {
            if (maxExclusive <= 1)
            {
                return 0;
            }

            uint limit = uint.MaxValue - (uint.MaxValue % (uint)maxExclusive);
            uint value;
            do
            {
                _rng.GetBytes(_rngBuffer);
                value = BitConverter.ToUInt32(_rngBuffer, 0);
            }
            while (value >= limit);

            return (int)(value % (uint)maxExclusive);
        }

        private IEnumerator RunCountdownCoroutine(CountdownClipInfo clipInfo, int requestedSeconds, int generation)
        {
            if (!File.Exists(clipInfo.FilePath))
            {
                Debug.LogWarning($"[Fluorine] Missing countdown file: '{clipInfo.FilePath}'");
                FinishAndRelease(generation);
                yield break;
            }

            string ext = Path.GetExtension(clipInfo.FilePath) ?? string.Empty;
            if (!SupportedExtensions.TryGetValue(ext, out AudioType audioType))
            {
                Debug.LogWarning($"[Fluorine] Unsupported countdown extension '{ext}'.");
                FinishAndRelease(generation);
                yield break;
            }

            string uri = new Uri(clipInfo.FilePath).AbsoluteUri;
            DownloadHandlerAudioClip handler = new DownloadHandlerAudioClip(uri, audioType)
            {
                streamAudio = false,
                compressed = false
            };

            UnityWebRequest req = new UnityWebRequest(uri, UnityWebRequest.kHttpVerbGET, handler, null);
            _activeRequest = req;

            yield return req.SendWebRequest();

            if (generation != _generation || !_inWorldScene)
            {
                if (_activeRequest == req)
                {
                    _activeRequest = null;
                }
                req.Dispose();
                yield break;
            }

            if (req.result != UnityWebRequest.Result.Success)
            {
                Debug.LogWarning($"[Fluorine] Countdown load failed for '{clipInfo.FileName}': {req.error}");
                if (_activeRequest == req)
                {
                    _activeRequest = null;
                }
                req.Dispose();
                FinishAndRelease(generation);
                yield break;
            }

            AudioClip clip = handler.audioClip;
            if (_activeRequest == req)
            {
                _activeRequest = null;
            }
            req.Dispose();

            if (clip == null || clip.loadState == AudioDataLoadState.Failed || clip.length <= 0.05f)
            {
                if (clip != null)
                {
                    UnityObject.Destroy(clip);
                }
                Debug.LogWarning($"[Fluorine] Invalid decoded countdown clip '{clipInfo.FileName}'.");
                FinishAndRelease(generation);
                yield break;
            }

            _currentClip = clip;

            float effectiveTZero = clipInfo.TZeroSeconds > 0f
                ? Mathf.Min(clipInfo.TZeroSeconds, clip.length)
                : Mathf.Min(requestedSeconds, clip.length);

            float effectiveEnd = clipInfo.EndSeconds > effectiveTZero
                ? Mathf.Min(clipInfo.EndSeconds, clip.length)
                : clip.length;

            float seekSeconds = 0f;
            bool hasPreAudioHold = requestedSeconds > effectiveTZero + 0.05f;

            if (hasPreAudioHold)
            {
                State = CountdownState.PreAudioHold;
                float remaining = requestedSeconds;
                CurrentMissionTime = -remaining;
                OnStateChanged?.Invoke();

                while (remaining > effectiveTZero)
                {
                    if (generation != _generation || !_inWorldScene)
                    {
                        yield break;
                    }

                    if (Application.isFocused)
                    {
                        remaining -= Time.unscaledDeltaTime;
                    }

                    CurrentMissionTime = -Mathf.Max(effectiveTZero, remaining);
                    yield return null;
                }

                seekSeconds = 0f;
            }
            else
            {
                seekSeconds = Mathf.Clamp(effectiveTZero - requestedSeconds, 0f, Mathf.Max(0f, clip.length - 0.05f));
            }

            if (generation != _generation || !_inWorldScene)
            {
                yield break;
            }

            _audioSource.clip = clip;
            _audioSource.priority = 0;
            _audioSource.volume = 0f;
            _audioSource.time = seekSeconds;
            _audioSource.Play();

            // Safety verification on the next frame for sample-accurate start offset.
            yield return null;
            if (generation != _generation || !_inWorldScene)
            {
                yield break;
            }

            if (_audioSource.isPlaying && Mathf.Abs(_audioSource.time - seekSeconds) > 0.35f)
            {
                _audioSource.time = seekSeconds;
            }

            State = CountdownState.Playing;
            CurrentMissionTime = _audioSource.time - effectiveTZero;
            OnStateChanged?.Invoke();

            float fadeInDuration = hasPreAudioHold ? 0.25f : 0.15f;
            float playElapsed = 0f;
            float notPlayingTimer = 0f;

            while (generation == _generation && _inWorldScene)
            {
                float clipPos = _audioSource.time;
                CurrentMissionTime = clipPos - effectiveTZero;

                playElapsed += Time.unscaledDeltaTime;
                float fadeIn = fadeInDuration > 0f ? Mathf.Clamp01(playElapsed / fadeInDuration) : 1f;
                float fadeOut = Mathf.Clamp01((effectiveEnd - clipPos) / 1.0f);
                _audioSource.volume = _settings.Volume * fadeIn * fadeOut;

                if (clipPos >= effectiveEnd - 0.02f)
                {
                    break;
                }

                if (_audioSource.isPlaying)
                {
                    notPlayingTimer = 0f;
                }
                else if (Application.isFocused)
                {
                    notPlayingTimer += Time.unscaledDeltaTime;
                    if (notPlayingTimer >= 0.5f)
                    {
                        break;
                    }
                }

                yield return null;
            }

            if (generation == _generation && _inWorldScene)
            {
                Debug.Log($"[Fluorine] Countdown finished ('{clipInfo.Title}'); resuming chatter.");
                FinishAndRelease(generation);
            }
        }

        private void FinishAndRelease(int generation)
        {
            if (generation != _generation)
            {
                return;
            }

            StopCountdownInternal(releaseChatter: true);
        }

        private void StopCountdownInternal(bool releaseChatter)
        {
            unchecked { _generation++; }
            if (_countdownCoroutine != null)
            {
                StopCoroutine(_countdownCoroutine);
                _countdownCoroutine = null;
            }

            if (_audioSource != null)
            {
                _audioSource.Stop();
                _audioSource.clip = null;
            }

            if (_currentClip != null)
            {
                UnityObject.Destroy(_currentClip);
                _currentClip = null;
            }

            if (_activeRequest != null)
            {
                try
                {
                    _activeRequest.Abort();
                }
                catch
                {
                    // Ignore abort errors on completed requests.
                }
                _activeRequest.Dispose();
                _activeRequest = null;
            }

            State = CountdownState.Idle;
            CurrentMissionTitle = string.Empty;
            CurrentMissionTime = 0f;
            OnStateChanged?.Invoke();

            if (releaseChatter)
            {
                _chatterPlayer?.ReleaseFromCountdown();
            }
        }

        private static string FormatMissionTime(float missionSeconds)
        {
            bool plus = missionSeconds >= 0f;
            float abs = Mathf.Abs(missionSeconds);
            int total = Mathf.FloorToInt(abs);
            int mins = total / 60;
            int secs = total % 60;
            return $"{(plus ? "T+" : "T-")}{mins:D2}:{secs:D2}";
        }
    }
}
