using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace Fluorine
{
    /// <summary>
    /// Persistent configuration for Fluorine, stored independently of SFS built-in AudioSettings.
    /// </summary>
    public class FluorineSettings
    {
        private const string SettingsFileName = "settings.json";

        public float Volume { get; set; } = 0.7f;
        public string AudioFolder { get; set; } = GetDefaultAudioFolder();
        public bool Shuffle { get; set; } = true;
        public float SilenceGapSeconds { get; set; } = 1.5f;
        public string LastOpeningTrack { get; set; } = string.Empty;
        public bool PreventRcsAudioMuting { get; set; } = true;
        public int MaxConcurrentRcsVoices { get; set; } = 4;
        public string CountdownFolder { get; set; } = string.Empty;
        public int CountdownDurationSeconds { get; set; } = 15;
        public string LastCountdownClip { get; set; } = string.Empty;
        public bool ShowCountdownHud { get; set; } = true;
        public bool HasCustomCountdownHudPos { get; set; } = false;
        public float CountdownHudPosX { get; set; } = 0f;
        public float CountdownHudPosY { get; set; } = 0f;
        public int CountdownHudLayoutVersion { get; set; } = 0;

        /// <summary>
        /// Resolves the countdown audio directory inside the mod folder when CountdownFolder is empty or relative.
        /// </summary>
        public string ResolveCountdownFolder(string modFolder)
        {
            if (string.IsNullOrWhiteSpace(CountdownFolder))
            {
                return string.IsNullOrEmpty(modFolder) ? "Countdowns" : Path.Combine(modFolder, "Countdowns");
            }

            if (Path.IsPathRooted(CountdownFolder) || string.IsNullOrEmpty(modFolder))
            {
                return CountdownFolder;
            }

            return Path.Combine(modFolder, CountdownFolder);
        }

        /// <summary>
        /// Loads settings from the mod folder, or creates and saves defaults if missing or unreadable.
        /// </summary>
        public static FluorineSettings Load(string modFolder)
        {
            FluorineSettings settings = new FluorineSettings();
            if (string.IsNullOrEmpty(modFolder))
            {
                return settings;
            }

            string path = Path.Combine(modFolder, SettingsFileName);
            if (!File.Exists(path))
            {
                settings.Clamp();
                settings.Save(modFolder);
                return settings;
            }

            try
            {
                string json = File.ReadAllText(path);
                FluorineSettings loaded = JsonConvert.DeserializeObject<FluorineSettings>(json);
                if (loaded != null)
                {
                    settings = loaded;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Fluorine] Failed to load settings from '{path}': {ex.Message}");
            }

            settings.Clamp();
            return settings;
        }

        /// <summary>
        /// Persists current settings to settings.json inside the mod folder.
        /// </summary>
        public void Save(string modFolder)
        {
            Clamp();
            if (string.IsNullOrEmpty(modFolder))
            {
                return;
            }

            string path = Path.Combine(modFolder, SettingsFileName);
            try
            {
                Directory.CreateDirectory(modFolder);
                string json = JsonConvert.SerializeObject(this, Formatting.Indented);
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Fluorine] Failed to save settings to '{path}': {ex.Message}");
            }
        }

        private static string GetDefaultAudioFolder()
        {
            string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (!string.IsNullOrWhiteSpace(music))
            {
                return music;
            }

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrWhiteSpace(profile) ? "Music" : Path.Combine(profile, "Music");
        }

        private void Clamp()
        {
            if (float.IsNaN(Volume) || float.IsInfinity(Volume))
            {
                Volume = 0.7f;
            }
            Volume = Mathf.Clamp01(Volume);

            if (float.IsNaN(SilenceGapSeconds) || float.IsInfinity(SilenceGapSeconds))
            {
                SilenceGapSeconds = 1.5f;
            }
            SilenceGapSeconds = Mathf.Clamp(SilenceGapSeconds, 0f, 60f);

            if (string.IsNullOrWhiteSpace(AudioFolder))
            {
                AudioFolder = GetDefaultAudioFolder();
            }

            if (LastOpeningTrack == null)
            {
                LastOpeningTrack = string.Empty;
            }

            MaxConcurrentRcsVoices = Mathf.Clamp(MaxConcurrentRcsVoices, 1, 16);

            if (CountdownFolder == null)
            {
                CountdownFolder = string.Empty;
            }

            if (LastCountdownClip == null)
            {
                LastCountdownClip = string.Empty;
            }

            CountdownDurationSeconds = Mathf.Clamp(CountdownDurationSeconds, 1, 3600);

            if (float.IsNaN(CountdownHudPosX) || float.IsInfinity(CountdownHudPosX) ||
                float.IsNaN(CountdownHudPosY) || float.IsInfinity(CountdownHudPosY))
            {
                HasCustomCountdownHudPos = false;
                CountdownHudPosX = 0f;
                CountdownHudPosY = 0f;
            }
        }
    }
}
