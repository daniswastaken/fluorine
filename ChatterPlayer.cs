using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using ModLoader.Helpers;
using SFS;
using UnityEngine;
using UnityEngine.Networking;
using UnityObject = UnityEngine.Object;

namespace Fluorine
{
    /// <summary>
    /// Streams real NASA radio chatter tracks endlessly while in launch/world mode using an isolated AudioSource.
    /// </summary>
    public class ChatterPlayer : MonoBehaviour
    {
        private enum PlayerState
        {
            Idle,
            Loading,
            Playing,
            Gap
        }

        private static readonly Dictionary<string, AudioType> SupportedExtensions =
            new Dictionary<string, AudioType>(StringComparer.OrdinalIgnoreCase)
            {
                { ".mp3", AudioType.MPEG },
                { ".ogg", AudioType.OGGVORBIS },
                { ".wav", AudioType.WAV },
                { ".aiff", AudioType.AIFF },
                { ".aif", AudioType.AIFF }
            };

        private readonly List<string> _allTracks = new List<string>();
        private readonly Queue<string> _queue = new Queue<string>();
        private readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();
        private readonly byte[] _rngBuffer = new byte[4];

        private FluorineSettings _settings;
        private string _modFolder;
        private AudioSource _audioSource;
        private UnityWebRequest _activeRequest;
        private AudioClip _currentClip;
        private Coroutine _playbackCoroutine;

        private PlayerState _state = PlayerState.Idle;
        private bool _inWorldScene;
        private bool _trackHasStarted;
        private float _notPlayingTimer;
        private int _loadGeneration;
        private int _consecutiveFailures;
        private string _currentTrackPath;
        private string _lastPlayedTrack;
        private bool _needsReshuffleOnWorldEnter = true;
        private bool _isFirstTrackOfWorldSession = true;
        private bool _wasInsideWorld;
        private bool _subscribedInsideWorld;
        private bool _isHeldForCountdown;
        private bool _resumeNeedsStartNext;
        private float _holdFadeMultiplier = 1f;
        private Coroutine _holdFadeCoroutine;

        public event Action<float> OnVolumeChanged;

        public bool IsHeldForCountdown => _isHeldForCountdown;

        /// <summary>
        /// Configures the isolated 2D AudioSource, loads track paths, and hooks World scene transitions.
        /// </summary>
        public void Initialize(FluorineSettings settings, string modFolder)
        {
            _settings = settings ?? new FluorineSettings();
            _modFolder = modFolder;

            _audioSource = gameObject.AddComponent<AudioSource>();
            _audioSource.playOnAwake = false;
            _audioSource.loop = false;
            _audioSource.spatialBlend = 0f;
            _audioSource.dopplerLevel = 0f;
            // Isolate completely from AudioListener volume/pause and any mixer/effects.
            _audioSource.ignoreListenerVolume = true;
            _audioSource.ignoreListenerPause = true;
            _audioSource.bypassEffects = true;
            _audioSource.bypassListenerEffects = true;
            _audioSource.bypassReverbZones = true;
            _audioSource.priority = 0;
            _audioSource.volume = _settings.Volume;

            ReloadTracks();

            SceneHelper.OnHomeSceneLoaded += OnHomeSceneLoaded;
            SceneHelper.OnHubSceneLoaded += OnHubSceneLoaded;
            SceneHelper.OnWorldSceneLoaded += OnWorldSceneLoaded;
            SceneHelper.OnWorldSceneUnloaded += OnWorldSceneUnloaded;

            TrySubscribeInsideWorld();
            if (!_subscribedInsideWorld)
            {
                StartCoroutine(WaitAndSubscribeInsideWorld());
            }
        }

        private void OnDestroy()
        {
            SceneHelper.OnHomeSceneLoaded -= OnHomeSceneLoaded;
            SceneHelper.OnHubSceneLoaded -= OnHubSceneLoaded;
            SceneHelper.OnWorldSceneLoaded -= OnWorldSceneLoaded;
            SceneHelper.OnWorldSceneUnloaded -= OnWorldSceneUnloaded;

            if (_subscribedInsideWorld && Base.worldBase != null && !(Base.worldBase.insideWorld is null))
            {
                Base.worldBase.insideWorld.OnChange -= OnInsideWorldChanged;
                _subscribedInsideWorld = false;
            }

            StopAndResetPlayback();
            _rng.Dispose();
        }

        private void OnApplicationQuit()
        {
            StopAndResetPlayback();
        }

        private void Update()
        {
            if (_audioSource != null && _settings != null)
            {
                _audioSource.volume = _settings.Volume * _holdFadeMultiplier;
            }

            if (_isHeldForCountdown)
            {
                return;
            }

            if (!_inWorldScene || _state != PlayerState.Playing || !_trackHasStarted)
            {
                return;
            }

            if (_audioSource.isPlaying)
            {
                _notPlayingTimer = 0f;
                return;
            }

            if (!Application.isFocused)
            {
                return;
            }

            // Require sustained non-playing state to avoid false triggers on brief frame hitches.
            _notPlayingTimer += Time.unscaledDeltaTime;
            if (_notPlayingTimer >= 0.5f)
            {
                _notPlayingTimer = 0f;
                _trackHasStarted = false;
                _state = PlayerState.Gap;
                StopAndCleanupCurrentTrack();
                _playbackCoroutine = StartCoroutine(GapThenPlayNextCoroutine(_loadGeneration));
            }
        }

        /// <summary>
        /// Scans the configured audio directory for supported audio files and rebuilds the play queue.
        /// </summary>
        public void ReloadTracks()
        {
            _allTracks.Clear();
            _queue.Clear();

            string folder = _settings.AudioFolder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                Debug.LogWarning($"[Fluorine] Audio folder does not exist: '{folder}'");
                return;
            }

            try
            {
                string[] files = Directory.GetFiles(folder);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    string ext = Path.GetExtension(file);
                    if (!string.IsNullOrEmpty(ext) && SupportedExtensions.ContainsKey(ext))
                    {
                        _allTracks.Add(file);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Fluorine] Failed to scan audio folder '{folder}': {ex.Message}");
                return;
            }

            Debug.Log($"[Fluorine] Found {_allTracks.Count} audio file(s) in '{folder}'.");
            if (_allTracks.Count > 0)
            {
                RefillQueue();
            }
        }

        /// <summary>
        /// Updates the independent chatter volume in [0, 1], persists it, and notifies UI listeners.
        /// </summary>
        public void SetVolume(float volume, bool save = true)
        {
            float clamped = Mathf.Clamp01(float.IsNaN(volume) ? 0f : volume);
            _settings.Volume = clamped;
            if (_audioSource != null)
            {
                _audioSource.volume = clamped * _holdFadeMultiplier;
            }

            if (save)
            {
                _settings.Save(_modFolder);
            }

            OnVolumeChanged?.Invoke(clamped);
        }

        /// <summary>
        /// Stops the current track and immediately starts the next track in the cycle (when in world mode).
        /// </summary>
        public void SkipNext()
        {
            if (!_inWorldScene || _allTracks.Count == 0 || _isHeldForCountdown)
            {
                return;
            }

            _consecutiveFailures = 0;
            StartNextTrack();
        }

        /// <summary>
        /// Fades down and pauses background chatter while a liftoff countdown sequence is active.
        /// </summary>
        public void HoldForCountdown()
        {
            if (_isHeldForCountdown)
            {
                return;
            }

            _isHeldForCountdown = true;
            if (_holdFadeCoroutine != null)
            {
                StopCoroutine(_holdFadeCoroutine);
                _holdFadeCoroutine = null;
            }

            if (_state == PlayerState.Playing && _audioSource != null && _currentClip != null)
            {
                _holdFadeCoroutine = StartCoroutine(FadeAndPauseChatterCoroutine(0.25f));
            }
            else if (_state == PlayerState.Loading)
            {
                StopAndResetPlayback();
                _resumeNeedsStartNext = _inWorldScene && _allTracks.Count > 0;
            }
            else if (_state == PlayerState.Gap)
            {
                unchecked { _loadGeneration++; }
                if (_playbackCoroutine != null)
                {
                    StopCoroutine(_playbackCoroutine);
                    _playbackCoroutine = null;
                }
                _state = PlayerState.Idle;
                _resumeNeedsStartNext = _inWorldScene && _allTracks.Count > 0;
            }
            else
            {
                _resumeNeedsStartNext = _inWorldScene && _allTracks.Count > 0;
            }
        }

        /// <summary>
        /// Resumes held background chatter gently once a liftoff countdown finishes or is cancelled.
        /// </summary>
        public void ReleaseFromCountdown()
        {
            if (!_isHeldForCountdown)
            {
                return;
            }

            _isHeldForCountdown = false;
            if (_holdFadeCoroutine != null)
            {
                StopCoroutine(_holdFadeCoroutine);
                _holdFadeCoroutine = null;
            }

            if (!_inWorldScene)
            {
                _holdFadeMultiplier = 1f;
                _resumeNeedsStartNext = false;
                return;
            }

            if (_state == PlayerState.Playing && _audioSource != null && _currentClip != null)
            {
                _notPlayingTimer = 0f;
                _holdFadeMultiplier = 0f;
                _audioSource.volume = 0f;
                _audioSource.UnPause();
                if (!_audioSource.isPlaying)
                {
                    _audioSource.Play();
                }
                _holdFadeCoroutine = StartCoroutine(FadeInChatterCoroutine(0.8f));
            }
            else if (_resumeNeedsStartNext || (_state == PlayerState.Idle && _allTracks.Count > 0))
            {
                _resumeNeedsStartNext = false;
                _holdFadeMultiplier = 1f;
                StartNextTrack();
            }
            else
            {
                _holdFadeMultiplier = 1f;
            }
        }

        /// <summary>
        /// Enables or disables shuffling, saves settings, and refreshes the upcoming queue.
        /// </summary>
        public void SetShuffle(bool enabled)
        {
            _settings.Shuffle = enabled;
            _settings.Save(_modFolder);
            _queue.Clear();
            if (_allTracks.Count > 0)
            {
                RefillQueue();
            }
        }

        /// <summary>
        /// Returns a human-readable status snapshot for the F1 debug console.
        /// </summary>
        public string GetStatusSummary()
        {
            string trackName = string.IsNullOrEmpty(_currentTrackPath) ? "None" : Path.GetFileName(_currentTrackPath);
            string timing = "00:00 / 00:00";
            if (_audioSource != null && _currentClip != null)
            {
                timing = $"{FormatTime(_audioSource.time)} / {FormatTime(_currentClip.length)}";
            }

            string rcsFixStatus = _settings.PreventRcsAudioMuting
                ? $"ON(max={_settings.MaxConcurrentRcsVoices})"
                : "OFF";
            string heldInfo = _isHeldForCountdown ? ", HeldForCountdown=True" : string.Empty;
            return $"[Fluorine] State={_state}, InWorld={_inWorldScene}{heldInfo}, Track='{trackName}' ({timing}), " +
                   $"Volume={Mathf.RoundToInt(_settings.Volume * 100f)}%, Queue={_queue.Count}/{_allTracks.Count}, " +
                   $"Shuffle={_settings.Shuffle}, RcsAudioFix={rcsFixStatus}, Folder='{_settings.AudioFolder}'";
        }

        /// <summary>
        /// Immediately reshuffles the upcoming track queue and resets the world-entry avoid-repeat tracking.
        /// </summary>
        public void ForceReshuffle()
        {
            if (_allTracks.Count == 0)
            {
                ReloadTracks();
            }

            if (_allTracks.Count == 0)
            {
                return;
            }

            ReshuffleForNewWorldSession("Manual reshuffle");
        }

        private void TrySubscribeInsideWorld()
        {
            if (_subscribedInsideWorld || Base.worldBase == null || Base.worldBase.insideWorld is null)
            {
                return;
            }

            // Initialize baseline before subscribing because Obs<T>.OnChange invokes immediately.
            _wasInsideWorld = Base.worldBase.insideWorld.Value;
            Base.worldBase.insideWorld.OnChange += OnInsideWorldChanged;
            _subscribedInsideWorld = true;
        }

        private IEnumerator WaitAndSubscribeInsideWorld()
        {
            while (!_subscribedInsideWorld)
            {
                TrySubscribeInsideWorld();
                if (_subscribedInsideWorld)
                {
                    yield break;
                }
                yield return null;
            }
        }

        private void OnHomeSceneLoaded()
        {
            _needsReshuffleOnWorldEnter = true;
        }

        private void OnHubSceneLoaded()
        {
            if (_needsReshuffleOnWorldEnter)
            {
                ReshuffleForNewWorldSession("Hub loaded after world selection");
            }
        }

        private void OnInsideWorldChanged()
        {
            bool nowInside = Base.worldBase != null &&
                             !(Base.worldBase.insideWorld is null) &&
                             Base.worldBase.insideWorld.Value;

            if (nowInside && !_wasInsideWorld)
            {
                ReshuffleForNewWorldSession("Play clicked on world list");
            }
            else if (!nowInside && _wasInsideWorld)
            {
                _needsReshuffleOnWorldEnter = true;
            }

            _wasInsideWorld = nowInside;
        }

        private void ReshuffleForNewWorldSession(string reason)
        {
            _needsReshuffleOnWorldEnter = false;
            _isFirstTrackOfWorldSession = true;

            if (_allTracks.Count == 0)
            {
                ReloadTracks();
            }

            if (_allTracks.Count == 0)
            {
                return;
            }

            string avoidFirst = !string.IsNullOrEmpty(_lastPlayedTrack)
                ? _lastPlayedTrack
                : _settings.LastOpeningTrack;
            RefillQueue(avoidFirst);

            if (_queue.Count > 0)
            {
                Debug.Log($"[Fluorine] Reshuffled queue ({reason}): {_queue.Count} tracks, next='{Path.GetFileName(_queue.Peek())}'.");
            }
        }

        private void OnWorldSceneLoaded()
        {
            _inWorldScene = true;
            _consecutiveFailures = 0;

            if (_allTracks.Count == 0)
            {
                ReloadTracks();
            }

            if (_allTracks.Count == 0)
            {
                Debug.LogWarning("[Fluorine] World scene loaded, but no supported audio files were found.");
                return;
            }

            if (_needsReshuffleOnWorldEnter)
            {
                ReshuffleForNewWorldSession("World scene entered");
            }

            RcsAudioProtector.ApplyToAllActiveRockets();
            RcsAudioProtector.ApplyToAllMusicPlayers();
            StartCoroutine(ApplyRcsAudioNextFrame());

            if (_isHeldForCountdown)
            {
                _resumeNeedsStartNext = true;
            }
            else if (_state == PlayerState.Idle)
            {
                StartNextTrack();
            }
        }

        private IEnumerator ApplyRcsAudioNextFrame()
        {
            yield return null;
            if (_inWorldScene)
            {
                RcsAudioProtector.ApplyToAllActiveRockets();
                RcsAudioProtector.ApplyToAllMusicPlayers();
            }
        }

        private void OnWorldSceneUnloaded()
        {
            _inWorldScene = false;
            _isHeldForCountdown = false;
            _resumeNeedsStartNext = false;
            StopAndResetPlayback();
        }

        private void StopAndResetPlayback()
        {
            unchecked { _loadGeneration++; }
            if (_playbackCoroutine != null)
            {
                StopCoroutine(_playbackCoroutine);
                _playbackCoroutine = null;
            }
            if (_holdFadeCoroutine != null)
            {
                StopCoroutine(_holdFadeCoroutine);
                _holdFadeCoroutine = null;
            }
            _holdFadeMultiplier = 1f;
            _state = PlayerState.Idle;
            _trackHasStarted = false;
            _notPlayingTimer = 0f;
            _currentTrackPath = null;
            StopAndCleanupCurrentTrack();
        }

        private IEnumerator FadeAndPauseChatterCoroutine(float duration)
        {
            float startMul = _holdFadeMultiplier;
            float elapsed = 0f;
            while (elapsed < duration && _isHeldForCountdown)
            {
                elapsed += Time.unscaledDeltaTime;
                float t = duration > 0f ? Mathf.Clamp01(elapsed / duration) : 1f;
                _holdFadeMultiplier = Mathf.Lerp(startMul, 0f, t);
                if (_audioSource != null && _settings != null)
                {
                    _audioSource.volume = _settings.Volume * _holdFadeMultiplier;
                }
                yield return null;
            }

            if (_isHeldForCountdown)
            {
                _holdFadeMultiplier = 0f;
                if (_audioSource != null)
                {
                    _audioSource.volume = 0f;
                    if (_audioSource.isPlaying)
                    {
                        _audioSource.Pause();
                    }
                }
            }

            _holdFadeCoroutine = null;
        }

        private IEnumerator FadeInChatterCoroutine(float duration)
        {
            float elapsed = 0f;
            _holdFadeMultiplier = 0f;
            while (elapsed < duration && !_isHeldForCountdown && _inWorldScene)
            {
                elapsed += Time.unscaledDeltaTime;
                float t = duration > 0f ? Mathf.Clamp01(elapsed / duration) : 1f;
                _holdFadeMultiplier = t;
                if (_audioSource != null && _settings != null)
                {
                    _audioSource.volume = _settings.Volume * _holdFadeMultiplier;
                }
                yield return null;
            }

            if (!_isHeldForCountdown)
            {
                _holdFadeMultiplier = 1f;
                if (_audioSource != null && _settings != null)
                {
                    _audioSource.volume = _settings.Volume;
                }
            }

            _holdFadeCoroutine = null;
        }

        private void StartNextTrack()
        {
            if (!_inWorldScene || _allTracks.Count == 0)
            {
                _state = PlayerState.Idle;
                return;
            }

            unchecked { _loadGeneration++; }
            if (_playbackCoroutine != null)
            {
                StopCoroutine(_playbackCoroutine);
                _playbackCoroutine = null;
            }

            _trackHasStarted = false;
            _notPlayingTimer = 0f;
            StopAndCleanupCurrentTrack();

            if (_queue.Count == 0)
            {
                RefillQueue();
            }

            if (_queue.Count == 0)
            {
                _state = PlayerState.Idle;
                return;
            }

            string nextPath = _queue.Dequeue();
            _currentTrackPath = nextPath;
            _lastPlayedTrack = nextPath;
            if (_isFirstTrackOfWorldSession)
            {
                _isFirstTrackOfWorldSession = false;
                _settings.LastOpeningTrack = Path.GetFileName(nextPath);
                _settings.Save(_modFolder);
            }
            _state = PlayerState.Loading;
            _playbackCoroutine = StartCoroutine(LoadAndPlayTrackCoroutine(nextPath, _loadGeneration));
        }

        private void RefillQueue(string avoidFirst = null)
        {
            _queue.Clear();
            if (_allTracks.Count == 0)
            {
                return;
            }

            List<string> cycle = new List<string>(_allTracks);
            if (_settings.Shuffle && cycle.Count > 1)
            {
                for (int i = cycle.Count - 1; i > 0; i--)
                {
                    int j = NextRandomInt(i + 1);
                    string tmp = cycle[i];
                    cycle[i] = cycle[j];
                    cycle[j] = tmp;
                }

                // Prevent repeating the last played or previous session's opening track at index 0.
                if (MatchesTrack(cycle[0], avoidFirst) ||
                    MatchesTrack(cycle[0], _lastPlayedTrack) ||
                    MatchesTrack(cycle[0], _settings.LastOpeningTrack))
                {
                    int swapIdx = NextRandomInt(cycle.Count - 1) + 1;
                    string tmp = cycle[0];
                    cycle[0] = cycle[swapIdx];
                    cycle[swapIdx] = tmp;
                }
            }

            foreach (string track in cycle)
            {
                _queue.Enqueue(track);
            }
        }

        private int NextRandomInt(int maxExclusive)
        {
            if (maxExclusive <= 1)
            {
                return 0;
            }

            uint limit = (uint)(uint.MaxValue - (uint.MaxValue % (uint)maxExclusive));
            uint value;
            do
            {
                _rng.GetBytes(_rngBuffer);
                value = BitConverter.ToUInt32(_rngBuffer, 0);
            }
            while (value >= limit);

            return (int)(value % (uint)maxExclusive);
        }

        private static bool MatchesTrack(string candidatePath, string reference)
        {
            if (string.IsNullOrEmpty(candidatePath) || string.IsNullOrEmpty(reference))
            {
                return false;
            }

            if (string.Equals(candidatePath, reference, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(Path.GetFileName(candidatePath), Path.GetFileName(reference), StringComparison.OrdinalIgnoreCase);
        }

        private IEnumerator GapThenPlayNextCoroutine(int generation)
        {
            if (_settings.SilenceGapSeconds > 0f)
            {
                yield return new WaitForSecondsRealtime(_settings.SilenceGapSeconds);
            }

            if (generation != _loadGeneration || !_inWorldScene)
            {
                yield break;
            }

            StartNextTrack();
        }

        private IEnumerator LoadAndPlayTrackCoroutine(string filePath, int generation)
        {
            if (!File.Exists(filePath))
            {
                Debug.LogWarning($"[Fluorine] Missing audio file: '{filePath}'");
                yield return HandleLoadFailure(generation);
                yield break;
            }

            string ext = Path.GetExtension(filePath) ?? string.Empty;
            if (!SupportedExtensions.TryGetValue(ext, out AudioType audioType))
            {
                Debug.LogWarning($"[Fluorine] Unsupported extension '{ext}' for '{filePath}'");
                yield return HandleLoadFailure(generation);
                yield break;
            }

            string uri = new Uri(filePath).AbsoluteUri;
            string fileName = Path.GetFileName(filePath);

            // Attempt 1: Stream directly from disk so 68-190 MB MP3s do not inflate into giant PCM buffers.
            bool started = false;
            yield return TryLoadClipCoroutine(uri, audioType, streamAudio: true, generation, ok => started = ok);

            if (generation != _loadGeneration || !_inWorldScene)
            {
                yield break;
            }

            if (!started)
            {
                Debug.LogWarning($"[Fluorine] Streaming playback failed for '{fileName}'; falling back to compressed load.");
                StopAndCleanupCurrentTrack();

                // Attempt 2: Keep audio compressed in RAM without streaming.
                yield return TryLoadClipCoroutine(uri, audioType, streamAudio: false, generation, ok => started = ok);

                if (generation != _loadGeneration || !_inWorldScene)
                {
                    yield break;
                }
            }

            if (!started)
            {
                Debug.LogError($"[Fluorine] Failed to load '{fileName}' in both streaming and compressed modes.");
                yield return HandleLoadFailure(generation);
                yield break;
            }

            _consecutiveFailures = 0;
            _trackHasStarted = true;
            _notPlayingTimer = 0f;
            _state = PlayerState.Playing;
            Debug.Log($"[Fluorine] Now playing: {fileName}");
        }

        private IEnumerator TryLoadClipCoroutine(
            string uri,
            AudioType audioType,
            bool streamAudio,
            int generation,
            Action<bool> onComplete)
        {
            DownloadHandlerAudioClip handler = new DownloadHandlerAudioClip(uri, audioType);
            if (streamAudio)
            {
                handler.streamAudio = true;
            }
            else
            {
                handler.compressed = true;
                handler.streamAudio = false;
            }

            UnityWebRequest req = new UnityWebRequest(uri, UnityWebRequest.kHttpVerbGET, handler, null);
            _activeRequest = req;

            yield return req.SendWebRequest();

            if (generation != _loadGeneration || !_inWorldScene)
            {
                if (_activeRequest == req)
                {
                    _activeRequest = null;
                }
                req.Dispose();
                onComplete(false);
                yield break;
            }

            if (req.result != UnityWebRequest.Result.Success)
            {
                Debug.LogWarning($"[Fluorine] Audio load error (stream={streamAudio}): {req.error}");
                if (_activeRequest == req)
                {
                    _activeRequest = null;
                }
                req.Dispose();
                onComplete(false);
                yield break;
            }

            AudioClip clip = handler.audioClip;
            if (clip == null || clip.loadState == AudioDataLoadState.Failed)
            {
                if (clip != null)
                {
                    UnityObject.Destroy(clip);
                }
                if (_activeRequest == req)
                {
                    _activeRequest = null;
                }
                req.Dispose();
                onComplete(false);
                yield break;
            }

            if (!streamAudio)
            {
                if (_activeRequest == req)
                {
                    _activeRequest = null;
                }
                req.Dispose();
            }

            _currentClip = clip;
            _audioSource.clip = clip;
            _audioSource.priority = 0;
            _audioSource.volume = _settings.Volume;
            _audioSource.Play();

            // Poll briefly to confirm playback actually starts (especially for streaming handles).
            float elapsed = 0f;
            while (!_audioSource.isPlaying && elapsed < 2.5f)
            {
                if (generation != _loadGeneration || !_inWorldScene)
                {
                    onComplete(false);
                    yield break;
                }
                elapsed += Time.unscaledDeltaTime;
                yield return null;
            }

            onComplete(_audioSource.isPlaying);
        }

        private IEnumerator HandleLoadFailure(int generation)
        {
            StopAndCleanupCurrentTrack();
            _consecutiveFailures++;

            if (_consecutiveFailures >= _allTracks.Count)
            {
                Debug.LogError("[Fluorine] All tracks failed to load; pausing auto-advance until reload or next scene.");
                _state = PlayerState.Idle;
                yield break;
            }

            yield return new WaitForSecondsRealtime(1.0f);
            if (generation == _loadGeneration && _inWorldScene)
            {
                StartNextTrack();
            }
        }

        private void StopAndCleanupCurrentTrack()
        {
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
                    // Ignore abort errors on already-completed requests.
                }
                _activeRequest.Dispose();
                _activeRequest = null;
            }
        }

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f || float.IsNaN(seconds) || float.IsInfinity(seconds))
            {
                return "00:00";
            }

            TimeSpan span = TimeSpan.FromSeconds(seconds);
            return span.TotalHours >= 1.0
                ? $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}"
                : $"{span.Minutes:D2}:{span.Seconds:D2}";
        }
    }
}
