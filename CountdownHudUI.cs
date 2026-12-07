using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using ModLoader.Helpers;
using SFS.Input;
using SFS.UI;
using SFS.UI.ModGUI;
using SFS.World;
using SFS.World.Maps;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using ModGUIButton = SFS.UI.ModGUI.Button;
using ModGUILabel = SFS.UI.ModGUI.Label;
using ModGUIType = SFS.UI.ModGUI.Type;
using UnityObject = UnityEngine.Object;

namespace Fluorine
{
    /// <summary>
    /// Native SFS Flight HUD widget for triggering, timing, and configuring real-life NASA liftoff countdowns.
    /// Visible only during active Flight View (hidden in Map, Pause/Menu dialogs, and non-world scenes).
    /// </summary>
    public class CountdownHudUI : MonoBehaviour
    {
        private const int WindowId = 784321;
        private const int CurrentHudLayoutVersion = 2;
        private const int WindowWidth = 400;
        private const int CompactHeight = 200;
        private const int ExpandedHeight = 385;
        private const int ContentWidth = 372;
        private const float DefaultPosY = 24f;

        private static CountdownHudUI _instance;

        private FluorineSettings _settings;
        private CountdownPlayer _countdown;
        private string _modFolder;

        private GameObject _holder;
        private Window _window;
        private DraggableWindowModule _draggableModule;
        private ModGUIButton _launchButton;
        private ModGUIButton _configButton;
        private ModGUILabel _statusLabel;
        private Container _settingsContainer;
        private TextInput _customInput;
        private bool _expanded;
        private bool _lastVisibleState;
        private CountdownState _lastUiState = CountdownState.Idle;
        private int _lastUiSecond = int.MinValue;
        private int _lastUiDuration = -1;
        private int _lastUiClipCount = -1;
        private Coroutine _buildCoroutine;

        public static bool IsInputFieldFocused
        {
            get
            {
                if (_instance == null ||
                    _instance._holder == null ||
                    !_instance._holder.activeInHierarchy ||
                    _instance._customInput == null ||
                    _instance._customInput.field == null)
                {
                    return false;
                }

                return _instance._customInput.field.isFocused;
            }
        }

        public void Initialize(FluorineSettings settings, CountdownPlayer countdown, string modFolder)
        {
            _instance = this;
            _settings = settings ?? new FluorineSettings();
            _countdown = countdown;
            _modFolder = modFolder;

            if (_countdown != null)
            {
                _countdown.OnStateChanged += HandleCountdownStateChanged;
            }

            SceneHelper.OnWorldSceneLoaded += OnWorldSceneLoaded;
            SceneHelper.OnWorldSceneUnloaded += OnWorldSceneUnloaded;
        }

        private void OnDestroy()
        {
            if (_instance == this)
            {
                _instance = null;
            }

            if (_countdown != null)
            {
                _countdown.OnStateChanged -= HandleCountdownStateChanged;
            }

            SceneHelper.OnWorldSceneLoaded -= OnWorldSceneLoaded;
            SceneHelper.OnWorldSceneUnloaded -= OnWorldSceneUnloaded;

            DestroyHud();
        }

        public void RefreshVisibilityNow()
        {
            UpdateHudState(forceTextRefresh: true);
        }

        public void ResetPosition()
        {
            if (_settings != null)
            {
                _settings.HasCustomCountdownHudPos = false;
                _settings.CountdownHudPosX = 0f;
                _settings.CountdownHudPosY = 0f;
                _settings.Save(_modFolder);
            }

            if (_window != null && _window.rectTransform != null)
            {
                _window.rectTransform.anchoredPosition = ClampToParentBounds(
                    _window.rectTransform,
                    ComputeDefaultPosition(_window.rectTransform));
            }
        }

        private void OnWorldSceneLoaded()
        {
            DestroyHud();
            _buildCoroutine = StartCoroutine(WaitAndBuildHudCoroutine());
        }

        private void OnWorldSceneUnloaded()
        {
            if (_buildCoroutine != null)
            {
                StopCoroutine(_buildCoroutine);
                _buildCoroutine = null;
            }

            DestroyHud();
        }

        private void HandleCountdownStateChanged()
        {
            UpdateHudState(forceTextRefresh: true);
        }

        private void Update()
        {
            if (_holder == null)
            {
                return;
            }

            if (IsInputFieldFocused && Input.GetKeyDown(KeyCode.Escape))
            {
                BlurInputField();
                if (_customInput != null && _countdown != null)
                {
                    _customInput.Text = _countdown.ConfiguredDurationSeconds.ToString(CultureInfo.InvariantCulture);
                }
            }

            UpdateHudState(forceTextRefresh: false);
        }

        private IEnumerator WaitAndBuildHudCoroutine()
        {
            float waited = 0f;
            while (GameManager.main == null || FindSceneUiRoot() == null)
            {
                if (waited >= 20f)
                {
                    Debug.LogWarning("[Fluorine] Timed out waiting for Flight UI canvas; countdown HUD not created.");
                    yield break;
                }
                waited += Time.unscaledDeltaTime;
                yield return null;
            }

            yield return null;
            BuildHud();
            _buildCoroutine = null;
        }

        private static Transform FindSceneUiRoot()
        {
            UnityEngine.SceneManagement.Scene active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!active.IsValid() || !active.isLoaded)
            {
                return null;
            }

            GameObject[] roots = active.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i] != null && roots[i].name == "--- UI ---")
                {
                    return roots[i].transform;
                }
            }

            return null;
        }

        private void BuildHud()
        {
            if (_holder != null)
            {
                return;
            }

            _holder = Builder.CreateHolder(Builder.SceneToAttach.CurrentScene, "Fluorine_CountdownHUD");
            if (_holder == null)
            {
                return;
            }

            RectTransform holderRect = _holder.AddComponent<RectTransform>();
            holderRect.anchorMin = Vector2.zero;
            holderRect.anchorMax = Vector2.one;
            holderRect.offsetMin = Vector2.zero;
            holderRect.offsetMax = Vector2.zero;

            _expanded = false;
            _window = Builder.CreateWindow(
                _holder.transform,
                WindowId,
                WindowWidth,
                CompactHeight,
                0,
                0,
                draggable: true,
                savePosition: false,
                opacity: 0.92f,
                titleText: "NASA COUNTDOWN");

            _window.CreateLayoutGroup(
                ModGUIType.Vertical,
                TextAnchor.UpperCenter,
                spacing: 10f,
                padding: new RectOffset(14, 14, 10, 10),
                disableChildSizeControl: true);

            RectTransform winRect = _window.rectTransform;
            winRect.anchorMin = new Vector2(0.5f, 0f);
            winRect.anchorMax = new Vector2(0.5f, 0f);
            winRect.pivot = new Vector2(0.5f, 0f);

            if (_settings.CountdownHudLayoutVersion < CurrentHudLayoutVersion)
            {
                _settings.HasCustomCountdownHudPos = false;
                _settings.CountdownHudPosX = 0f;
                _settings.CountdownHudPosY = 0f;
                _settings.CountdownHudLayoutVersion = CurrentHudLayoutVersion;
                _settings.Save(_modFolder);
            }

            Vector2 initialPos = _settings.HasCustomCountdownHudPos
                ? new Vector2(_settings.CountdownHudPosX, _settings.CountdownHudPosY)
                : ComputeDefaultPosition(winRect);
            winRect.anchoredPosition = ClampToParentBounds(winRect, initialPos);

            _draggableModule = _window.gameObject != null ? _window.gameObject.GetComponent<DraggableWindowModule>() : null;
            if (_draggableModule != null)
            {
                _draggableModule.OnDropAction += OnWindowDropped;
            }

            // Primary action row: [LIFTOFF T-15s] [SET]
            Container topRow = Builder.CreateContainer(_window.ChildrenHolder, 0, 0);
            topRow.Size = new Vector2(ContentWidth, 54);
            topRow.CreateLayoutGroup(
                ModGUIType.Horizontal,
                TextAnchor.MiddleCenter,
                spacing: 10f,
                padding: new RectOffset(0, 0, 0, 0),
                disableChildSizeControl: true);

            _launchButton = Builder.CreateButton(topRow.rectTransform, 254, 54, 0, 0, OnLaunchOrStopClicked, "LIFTOFF");
            ConfigureButtonText(_launchButton, 12f, 22f);
            _configButton = Builder.CreateButton(topRow.rectTransform, 108, 54, 0, 0, OnToggleExpandClicked, "SET");
            ConfigureButtonText(_configButton, 12f, 20f);

            // Status / current mission readout
            _statusLabel = Builder.CreateLabel(_window.ChildrenHolder, ContentWidth, 32, 0, 0, string.Empty);
            _statusLabel.AutoFontResize = true;
            _statusLabel.FontSize = 22f;
            _statusLabel.TextAlignment = TextAlignmentOptions.Center;

            // Expandable duration configuration drawer
            _settingsContainer = Builder.CreateContainer(_window.ChildrenHolder, 0, 0);
            _settingsContainer.Size = new Vector2(ContentWidth, 174);
            _settingsContainer.CreateLayoutGroup(
                ModGUIType.Vertical,
                TextAnchor.UpperCenter,
                spacing: 10f,
                padding: new RectOffset(0, 0, 6, 0),
                disableChildSizeControl: true);

            ModGUILabel header = Builder.CreateLabel(_settingsContainer.rectTransform, ContentWidth, 28, 0, 0, "Countdown Length (sec):");
            header.AutoFontResize = true;
            header.FontSize = 20f;
            header.TextAlignment = TextAlignmentOptions.Center;

            Container presetRow = Builder.CreateContainer(_settingsContainer.rectTransform, 0, 0);
            presetRow.Size = new Vector2(ContentWidth, 48);
            presetRow.CreateLayoutGroup(
                ModGUIType.Horizontal,
                TextAnchor.MiddleCenter,
                spacing: 8f,
                padding: new RectOffset(0, 0, 0, 0),
                disableChildSizeControl: true);

            int[] presets = { 10, 15, 20, 30, 60 };
            for (int i = 0; i < presets.Length; i++)
            {
                int presetVal = presets[i];
                ModGUIButton presetBtn = Builder.CreateButton(presetRow.rectTransform, 68, 48, 0, 0, () => ApplyPresetDuration(presetVal), $"{presetVal}s");
                ConfigureButtonText(presetBtn, 12f, 20f);
            }

            Container customRow = Builder.CreateContainer(_settingsContainer.rectTransform, 0, 0);
            customRow.Size = new Vector2(ContentWidth, 54);
            customRow.CreateLayoutGroup(
                ModGUIType.Horizontal,
                TextAnchor.MiddleCenter,
                spacing: 10f,
                padding: new RectOffset(0, 0, 0, 0),
                disableChildSizeControl: true);

            string initDur = (_countdown != null ? _countdown.ConfiguredDurationSeconds : _settings.CountdownDurationSeconds)
                .ToString(CultureInfo.InvariantCulture);
            _customInput = Builder.CreateTextInput(customRow.rectTransform, 222, 54, 0, 0, initDur, null);
            if (_customInput.field != null)
            {
                _customInput.field.contentType = TMP_InputField.ContentType.IntegerNumber;
                _customInput.field.characterLimit = 4;
                if (_customInput.field.textComponent != null)
                {
                    _customInput.field.textComponent.enableAutoSizing = true;
                    _customInput.field.textComponent.fontSizeMin = 12f;
                    _customInput.field.textComponent.fontSizeMax = 24f;
                }
                _customInput.field.onSubmit.AddListener(_ => ApplyCustomInputDuration());
                _customInput.field.onEndEdit.AddListener(_ => ApplyCustomInputDuration());
            }

            ModGUIButton applyBtn = Builder.CreateButton(customRow.rectTransform, 140, 54, 0, 0, ApplyCustomInputDuration, "APPLY");
            ConfigureButtonText(applyBtn, 12f, 20f);

            _settingsContainer.Active = false;
            ForceRebuildWindowLayout();
            UpdateHudState(forceTextRefresh: true);
        }

        private void DestroyHud()
        {
            if (_draggableModule != null)
            {
                _draggableModule.OnDropAction -= OnWindowDropped;
                _draggableModule = null;
            }

            if (_holder != null)
            {
                UnityObject.Destroy(_holder);
                _holder = null;
            }

            _window = null;
            _launchButton = null;
            _configButton = null;
            _statusLabel = null;
            _settingsContainer = null;
            _customInput = null;
            _expanded = false;
            _lastVisibleState = false;
            _lastUiSecond = int.MinValue;
            _lastUiDuration = -1;
            _lastUiClipCount = -1;
        }

        private void OnWindowDropped()
        {
            if (_window == null || _window.rectTransform == null || _settings == null)
            {
                return;
            }

            Vector2 clamped = ClampToParentBounds(_window.rectTransform, _window.rectTransform.anchoredPosition);
            _window.rectTransform.anchoredPosition = clamped;
            _settings.HasCustomCountdownHudPos = true;
            _settings.CountdownHudPosX = clamped.x;
            _settings.CountdownHudPosY = clamped.y;
            _settings.Save(_modFolder);
        }

        private void OnLaunchOrStopClicked()
        {
            if (_countdown == null)
            {
                return;
            }

            BlurInputField();

            if (_countdown.IsActive)
            {
                _countdown.CancelCountdown();
                return;
            }

            if (_expanded)
            {
                SetExpanded(false);
            }

            _countdown.StartCountdown();
        }

        private void OnToggleExpandClicked()
        {
            SetExpanded(!_expanded);
        }

        private void SetExpanded(bool expanded)
        {
            _expanded = expanded;
            if (_settingsContainer != null)
            {
                _settingsContainer.Active = expanded;
            }

            if (_configButton != null)
            {
                _configButton.Text = expanded ? "HIDE" : "SET";
            }

            if (_window != null && _window.rectTransform != null)
            {
                _window.Size = new Vector2(WindowWidth, expanded ? ExpandedHeight : CompactHeight);
                _window.rectTransform.anchoredPosition = ClampToParentBounds(_window.rectTransform, _window.rectTransform.anchoredPosition);
            }

            if (!expanded)
            {
                BlurInputField();
            }
            else if (_customInput != null && _countdown != null && !IsInputFieldFocused)
            {
                _customInput.Text = _countdown.ConfiguredDurationSeconds.ToString(CultureInfo.InvariantCulture);
            }

            ForceRebuildWindowLayout();
        }

        private void ApplyPresetDuration(int seconds)
        {
            if (_countdown == null)
            {
                return;
            }

            _countdown.SetDurationSeconds(seconds);
            if (_customInput != null)
            {
                _customInput.Text = _countdown.ConfiguredDurationSeconds.ToString(CultureInfo.InvariantCulture);
            }
            BlurInputField();
            UpdateHudState(forceTextRefresh: true);
        }

        private void ApplyCustomInputDuration()
        {
            if (_countdown == null || _customInput == null)
            {
                return;
            }

            string raw = (_customInput.Text ?? string.Empty).Trim();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                _countdown.SetDurationSeconds(parsed);
            }

            _customInput.Text = _countdown.ConfiguredDurationSeconds.ToString(CultureInfo.InvariantCulture);
            BlurInputField();
            UpdateHudState(forceTextRefresh: true);
        }

        private void BlurInputField()
        {
            if (_customInput != null && _customInput.field != null && _customInput.field.isFocused)
            {
                _customInput.field.DeactivateInputField();
            }

            if (EventSystem.current != null &&
                _customInput != null &&
                _customInput.field != null &&
                EventSystem.current.currentSelectedGameObject == _customInput.field.gameObject)
            {
                EventSystem.current.SetSelectedGameObject(null);
            }
        }

        private void UpdateHudState(bool forceTextRefresh)
        {
            if (_holder == null)
            {
                return;
            }

            bool shouldShow = IsFlightHudVisible();
            if (shouldShow != _lastVisibleState || _holder.activeSelf != shouldShow)
            {
                _lastVisibleState = shouldShow;
                _holder.SetActive(shouldShow);
                if (!shouldShow)
                {
                    BlurInputField();
                    return;
                }
                forceTextRefresh = true;
            }

            if (!shouldShow || _countdown == null || _launchButton == null || _statusLabel == null)
            {
                return;
            }

            CountdownState state = _countdown.State;
            int dur = _countdown.ConfiguredDurationSeconds;
            int clipCount = _countdown.ClipCount;
            int displaySec = state == CountdownState.Playing || state == CountdownState.PreAudioHold
                ? Mathf.FloorToInt(_countdown.CurrentMissionTime)
                : -dur;

            if (!forceTextRefresh &&
                state == _lastUiState &&
                displaySec == _lastUiSecond &&
                dur == _lastUiDuration &&
                clipCount == _lastUiClipCount)
            {
                return;
            }

            _lastUiState = state;
            _lastUiSecond = displaySec;
            _lastUiDuration = dur;
            _lastUiClipCount = clipCount;

            switch (state)
            {
                case CountdownState.Loading:
                    _launchButton.Text = "LOADING...";
                    _launchButton.TextColor = new Color(1f, 0.9f, 0.55f);
                    _statusLabel.Text = ShortenTitle(_countdown.CurrentMissionTitle);
                    _statusLabel.Color = new Color(0.85f, 0.9f, 1f);
                    break;

                case CountdownState.PreAudioHold:
                case CountdownState.Playing:
                {
                    float t = _countdown.CurrentMissionTime;
                    if (t < 0f)
                    {
                        int rem = Mathf.CeilToInt(-t);
                        _launchButton.Text = $"{FormatClock(rem, negative: true)} [STOP]";
                        _launchButton.TextColor = rem <= 10
                            ? new Color(1f, 0.78f, 0.28f)
                            : new Color(0.95f, 0.95f, 1f);
                    }
                    else
                    {
                        int elapsed = Mathf.FloorToInt(t);
                        _launchButton.Text = $"LIFTOFF +{elapsed:D2}s";
                        _launchButton.TextColor = new Color(0.45f, 1f, 0.55f);
                    }

                    _statusLabel.Text = ShortenTitle(_countdown.CurrentMissionTitle);
                    _statusLabel.Color = new Color(0.85f, 0.95f, 1f);
                    break;
                }

                default:
                    _launchButton.Text = $"LIFTOFF {FormatShortDuration(dur)}";
                    _launchButton.TextColor = clipCount > 0
                        ? Color.white
                        : new Color(1f, 0.65f, 0.45f);
                    _statusLabel.Text = clipCount > 0
                        ? $"{clipCount} NASA launches ready"
                        : "No countdown audio found";
                    _statusLabel.Color = clipCount > 0
                        ? new Color(0.78f, 0.84f, 0.92f)
                        : new Color(1f, 0.58f, 0.4f);
                    break;
            }
        }

        private bool IsFlightHudVisible()
        {
            if (_settings == null || !_settings.ShowCountdownHud || GameManager.main == null || ScreenManager.main == null)
            {
                return false;
            }

            if (ScreenManager.main.CurrentScreen != GameManager.main.world_Input)
            {
                return false;
            }

            if (Map.manager != null && !(Map.manager.mapMode is null) && Map.manager.mapMode.Value)
            {
                return false;
            }

            return true;
        }

        private void ForceRebuildWindowLayout()
        {
            if (_settingsContainer != null && _settingsContainer.rectTransform != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_settingsContainer.rectTransform);
            }

            if (_window == null)
            {
                return;
            }

            if (_window.ChildrenHolder is RectTransform childrenRect)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(childrenRect);
            }

            if (_window.rectTransform != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_window.rectTransform);
            }
        }

        private static void ConfigureButtonText(ModGUIButton button, float minSize, float maxSize)
        {
            if (button == null || button.gameObject == null)
            {
                return;
            }

            TMP_Text tmp = button.gameObject.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null)
            {
                tmp.enableAutoSizing = true;
                tmp.fontSizeMin = minSize;
                tmp.fontSizeMax = maxSize;
                tmp.overflowMode = TextOverflowModes.Ellipsis;
            }
        }

        private static Vector2 ComputeDefaultPosition(RectTransform target)
        {
            RectTransform parent = target != null ? target.parent as RectTransform : null;
            float defaultX = (parent != null && parent.rect.width > 0f)
                ? -0.27f * parent.rect.width
                : -685f;
            return new Vector2(defaultX, DefaultPosY);
        }

        private static Vector2 ClampToParentBounds(RectTransform target, Vector2 pos)
        {
            RectTransform parent = target.parent as RectTransform;
            if (parent == null || parent.rect.width <= 0f || parent.rect.height <= 0f)
            {
                return pos;
            }

            float halfParentW = parent.rect.width * 0.5f;
            float parentH = parent.rect.height;
            float halfTargetW = target.sizeDelta.x * 0.5f;
            float targetH = target.sizeDelta.y;

            float minX = -halfParentW + halfTargetW + 6f;
            float maxX = halfParentW - halfTargetW - 6f;
            if (minX > maxX)
            {
                minX = maxX = 0f;
            }

            float minY = 6f;
            float maxY = Mathf.Max(minY, parentH - targetH - 6f);

            return new Vector2(Mathf.Clamp(pos.x, minX, maxX), Mathf.Clamp(pos.y, minY, maxY));
        }

        private static string FormatShortDuration(int seconds)
        {
            if (seconds < 60 || seconds % 60 != 0)
            {
                return $"T-{seconds}s";
            }

            return $"T-{seconds / 60}m";
        }

        private static string FormatClock(int seconds, bool negative)
        {
            int mins = seconds / 60;
            int secs = seconds % 60;
            return $"{(negative ? "T-" : "T+")}{mins:D2}:{secs:D2}";
        }

        private static string ShortenTitle(string title)
        {
            if (string.IsNullOrEmpty(title))
            {
                return string.Empty;
            }

            return title.Length <= 30 ? title : title.Substring(0, 27) + "...";
        }

        /// <summary>
        /// Blocks SFS flight keybindings while the player is typing into the custom countdown duration box.
        /// </summary>
        [HarmonyPatch(typeof(KeysNode), nameof(KeysNode.ProcessInput), new[] { typeof(Dictionary<I_Key, Action>) })]
        private static class KeysNodeProcessInputGuardPatch
        {
            [HarmonyPrefix]
            private static bool Prefix()
            {
                return !IsInputFieldFocused;
            }
        }
    }
}
