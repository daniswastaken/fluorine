using System;
using System.Globalization;
using HarmonyLib;
using ModLoader;
using UnityEngine;
using ModConsole = ModLoader.IO.Console;
using UnityObject = UnityEngine.Object;

namespace Fluorine
{
    /// <summary>
    /// Entry point for Fluorine: endless NASA radio chatter, real-life liftoff countdowns,
    /// RCS audio voice-starvation protection, and an independent Settings volume slider.
    /// </summary>
    public class Main : Mod
    {
        public static FluorineSettings Settings { get; private set; }

        private ChatterPlayer _player;
        private CountdownPlayer _countdown;
        private CountdownHudUI _countdownHud;
        private Harmony _harmony;

        public override string ModNameID => "daniswastaken.fluorine";
        public override string DisplayName => "Fluorine";
        public override string Author => "daniswastaken";
        public override string MinimumGameVersionNecessary => "1.6.00.16";
        public override string ModVersion => "1.0.0";
        public override string Description =>
            "Plays endless real NASA radio chatter during launch/flight mode, triggers real-life multi-variation NASA liftoff countdowns with custom T-minus timers from the flight HUD, protects game/chatter audio from RCS voice muting, and adds an independent Settings volume slider.";

        public override void Early_Load()
        {
            Settings = FluorineSettings.Load(ModFolder);
            _harmony = new Harmony(ModNameID);
            _harmony.PatchAll();
            Debug.Log($"[Fluorine] Harmony audio & input patches applied (v{ModVersion}).");
        }

        public override void Load()
        {
            if (Settings == null)
            {
                Settings = FluorineSettings.Load(ModFolder);
            }

            GameObject managerGo = new GameObject("Fluorine_Manager");
            UnityObject.DontDestroyOnLoad(managerGo);

            _player = managerGo.AddComponent<ChatterPlayer>();
            _player.Initialize(Settings, ModFolder);

            _countdown = managerGo.AddComponent<CountdownPlayer>();
            _countdown.Initialize(Settings, _player, ModFolder);

            _countdownHud = managerGo.AddComponent<CountdownHudUI>();
            _countdownHud.Initialize(Settings, _countdown, ModFolder);

            _player.StartCoroutine(FluorineSettingsUI.WaitAndInject(_player, Settings));

            ModConsole.commands.Add(HandleConsoleCommand);

            Debug.Log($"[Fluorine] Loaded v{ModVersion}. Folder='{Settings.AudioFolder}', Volume={Mathf.RoundToInt(Settings.Volume * 100f)}%, CountdownClips={_countdown.ClipCount}, RcsAudioFix={(Settings.PreventRcsAudioMuting ? "ON" : "OFF")}.");
        }

        private bool HandleConsoleCommand(string rawInput)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                return false;
            }

            string trimmed = rawInput.Trim();
            if (!trimmed.Equals("fluorine", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.StartsWith("fluorine ", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string[] parts = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 || parts[1].Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                ModConsole.main.WriteText(
                    "[Fluorine] Commands: fluorine status | fluorine next | fluorine reshuffle | fluorine volume <0-100> | fluorine shuffle <on|off> | fluorine rcsfix <on|off> | fluorine rcsvoices <1-16> | fluorine countdown [seconds|stop|list|time <sec>] | fluorine hud <on|off|reset> | fluorine reload");
                return true;
            }

            string sub = parts[1].ToLowerInvariant();
            switch (sub)
            {
                case "status":
                    ModConsole.main.WriteText(_player.GetStatusSummary());
                    ModConsole.main.WriteText(_countdown.GetStatusSummary());
                    return true;

                case "next":
                    _player.SkipNext();
                    ModConsole.main.WriteText("[Fluorine] Skipped to next track.");
                    return true;

                case "reshuffle":
                    _player.ForceReshuffle();
                    ModConsole.main.WriteText(_player.GetStatusSummary());
                    return true;

                case "reload":
                    _player.ReloadTracks();
                    _countdown.ReloadCountdowns();
                    ModConsole.main.WriteText(_player.GetStatusSummary());
                    ModConsole.main.WriteText(_countdown.GetStatusSummary());
                    return true;

                case "volume":
                    if (parts.Length >= 3 &&
                        float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
                    {
                        float clampedPct = Mathf.Clamp(pct, 0f, 100f);
                        _player.SetVolume(clampedPct / 100f);
                        ModConsole.main.WriteText($"[Fluorine] Volume set to {Mathf.RoundToInt(clampedPct)}%.");
                    }
                    else
                    {
                        ModConsole.main.WriteText("[Fluorine] Usage: fluorine volume <0-100>");
                    }
                    return true;

                case "shuffle":
                    if (parts.Length >= 3 &&
                        (parts[2].Equals("on", StringComparison.OrdinalIgnoreCase) ||
                         parts[2].Equals("off", StringComparison.OrdinalIgnoreCase)))
                    {
                        bool enabled = parts[2].Equals("on", StringComparison.OrdinalIgnoreCase);
                        _player.SetShuffle(enabled);
                        ModConsole.main.WriteText($"[Fluorine] Shuffle={(enabled ? "on" : "off")}.");
                    }
                    else
                    {
                        ModConsole.main.WriteText("[Fluorine] Usage: fluorine shuffle <on|off>");
                    }
                    return true;

                case "rcsfix":
                    if (parts.Length >= 3 &&
                        (parts[2].Equals("on", StringComparison.OrdinalIgnoreCase) ||
                         parts[2].Equals("off", StringComparison.OrdinalIgnoreCase)))
                    {
                        bool enabled = parts[2].Equals("on", StringComparison.OrdinalIgnoreCase);
                        Settings.PreventRcsAudioMuting = enabled;
                        Settings.Save(ModFolder);
                        RcsAudioProtector.ApplyToAllActiveRockets();
                        RcsAudioProtector.ApplyToAllMusicPlayers();
                        ModConsole.main.WriteText($"[Fluorine] RcsAudioFix={(enabled ? "on" : "off")}.");
                    }
                    else
                    {
                        ModConsole.main.WriteText("[Fluorine] Usage: fluorine rcsfix <on|off>");
                    }
                    return true;

                case "rcsvoices":
                    if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxV))
                    {
                        Settings.MaxConcurrentRcsVoices = Mathf.Clamp(maxV, 1, 16);
                        Settings.Save(ModFolder);
                        RcsAudioProtector.ApplyToAllActiveRockets();
                        ModConsole.main.WriteText($"[Fluorine] MaxConcurrentRcsVoices={Settings.MaxConcurrentRcsVoices}.");
                    }
                    else
                    {
                        ModConsole.main.WriteText("[Fluorine] Usage: fluorine rcsvoices <1-16>");
                    }
                    return true;

                case "countdown":
                    if (parts.Length == 2)
                    {
                        bool started = _countdown.StartCountdown();
                        ModConsole.main.WriteText(started
                            ? _countdown.GetStatusSummary()
                            : "[Fluorine] Cannot start countdown (must be in World/Flight mode with countdown clips present).");
                    }
                    else
                    {
                        string arg = parts[2].ToLowerInvariant();
                        if (arg == "stop" || arg == "cancel" || arg == "abort")
                        {
                            _countdown.CancelCountdown();
                            ModConsole.main.WriteText("[Fluorine] Countdown cancelled.");
                        }
                        else if (arg == "list")
                        {
                            ModConsole.main.WriteText(_countdown.GetClipListSummary());
                        }
                        else if (arg == "time")
                        {
                            if (parts.Length >= 4 && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs))
                            {
                                _countdown.SetDurationSeconds(secs);
                                ModConsole.main.WriteText($"[Fluorine] Countdown duration set to T-{_countdown.ConfiguredDurationSeconds}s.");
                            }
                            else
                            {
                                ModConsole.main.WriteText("[Fluorine] Usage: fluorine countdown time <1-3600>");
                            }
                        }
                        else if (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int overrideSec))
                        {
                            bool started = _countdown.StartCountdown(overrideSec);
                            ModConsole.main.WriteText(started
                                ? _countdown.GetStatusSummary()
                                : "[Fluorine] Cannot start countdown (must be in World/Flight mode with countdown clips present).");
                        }
                        else
                        {
                            ModConsole.main.WriteText("[Fluorine] Usage: fluorine countdown [seconds|stop|list|time <1-3600>]");
                        }
                    }
                    return true;

                case "hud":
                    if (parts.Length >= 3)
                    {
                        string hudArg = parts[2].ToLowerInvariant();
                        if (hudArg == "on")
                        {
                            Settings.ShowCountdownHud = true;
                            Settings.Save(ModFolder);
                            _countdownHud?.RefreshVisibilityNow();
                            ModConsole.main.WriteText("[Fluorine] Countdown HUD enabled.");
                        }
                        else if (hudArg == "off")
                        {
                            Settings.ShowCountdownHud = false;
                            Settings.Save(ModFolder);
                            _countdownHud?.RefreshVisibilityNow();
                            ModConsole.main.WriteText("[Fluorine] Countdown HUD hidden.");
                        }
                        else if (hudArg == "reset")
                        {
                            _countdownHud?.ResetPosition();
                            ModConsole.main.WriteText("[Fluorine] Countdown HUD position reset.");
                        }
                        else
                        {
                            ModConsole.main.WriteText("[Fluorine] Usage: fluorine hud <on|off|reset>");
                        }
                    }
                    else
                    {
                        ModConsole.main.WriteText("[Fluorine] Usage: fluorine hud <on|off|reset>");
                    }
                    return true;

                default:
                    ModConsole.main.WriteText("[Fluorine] Unknown subcommand. Run 'fluorine help'.");
                    return true;
            }
        }
    }
}
