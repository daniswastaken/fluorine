# Fluorine

A real NASA radio chatter and authentic multi-variation liftoff countdown mod for **Spaceflight Simulator** (`v1.6.00.16`, Unity Mono / `.NET Framework 4.8`), complete with an SFS-native Flight HUD timer, independent Settings volume slider, and FMOD RCS voice-starvation protection.

## Features

- **Endless NASA Radio Chatter:** Streams mission radio ambience continuously during flight using an isolated 2D `AudioSource` (`ignoreListenerVolume`, `ignoreListenerPause`, `priority = 0`), reshuffling with cryptographic randomness (`RandomNumberGenerator`) and no-repeat protection every time you enter a world from the world list.
- **Real-Life Liftoff Countdowns (11 Variations):** Includes verified `tZeroSeconds` anchors across Apollo (8, 11, 15, 17), Space Shuttle (STS-129, STS-131, STS-133, STS-134, STS-135), and Artemis (I & II) launches. Automatically pauses/fades background chatter during countdown and gently resumes it after liftoff commentary.
- **Custom T-Minus Timer HUD:** Draggable translucent Flight HUD (`NASA COUNTDOWN`) visible only in active Flight View (auto-hidden in Map view and menus) with quick presets (`10s`, `15s`, `20s`, `30s`, `60s`) plus custom integer durations (`1–3600s`). Sample-accurate seeking starts directly at `T-minus` (or counts down cleanly into the audio if longer than the clip's pre-T0 lead-in). SFS flight hotkeys are automatically blocked while typing a custom duration.
- **RCS Audio Muting Protection:** Prevents stacked RCS thruster arrays from exhausting Unity FMOD channels and silencing engine roars, music, UI sounds, or NASA chatter by enforcing FMOD voice priorities and clustering concurrent RCS emitters.
- **Independent Settings Slider:** Adds a dedicated **Fluorine Chatter** slider directly beneath SFS's Music slider in Settings.

## Controls & Commands

- **Flight HUD (`NASA COUNTDOWN`):**
  - `LIFTOFF` / `[STOP]`: Start or abort a countdown sequence.
  - `SET` / `HIDE`: Toggle presets (`10s`–`60s`) and custom seconds input (`APPLY` / `Enter`, `Esc` to cancel typing).
  - Drag title bar to reposition (saved automatically).
- **`F1` Developer Console:**
  - `fluorine help` — List all commands
  - `fluorine status` — Show chatter track, countdown timer, queue, and RCS fix state
  - `fluorine next` — Skip to next chatter track
  - `fluorine reshuffle` — Reshuffle upcoming chatter queue
  - `fluorine volume <0-100>` — Set Fluorine volume
  - `fluorine shuffle <on|off>` — Toggle chatter shuffle
  - `fluorine rcsfix <on|off>` — Toggle RCS audio voice-starvation protection
  - `fluorine rcsvoices <1-16>` — Set max concurrent RCS audio clusters
  - `fluorine countdown [seconds|stop|list|time <1-3600>]` — Trigger, stop, list clips, or configure countdown length
  - `fluorine hud <on|off|reset>` — Show, hide, or reset Flight HUD position
  - `fluorine reload` — Rescan chatter tracks and `Countdowns/`

Configuration is persisted in `Mods/Fluorine/settings.json` after first launch.

## Audio Setup (Not Bundled in Git)

Audio files (`.mp3`) are excluded from this repository because they are sourced from third-party YouTube uploads of historical NASA broadcasts and space ambience compilations. A helper script is included to fetch and EBU R128 loudness-normalize (`-16.0 LUFS`, `-1.5 dBTP`) all 11 countdowns + the 5 NASA chatter ambience tracks locally using `yt-dlp` and `ffmpeg`:

```powershell
# Download and normalize both countdowns (into Mods/Fluorine/Countdowns) and chatter ambience (into ~/Music)
python scripts/setup_audio.py --all --countdowns-dir "C:\Path\To\Spaceflight Simulator Game\Mods\Fluorine\Countdowns"
```

### Chatter Ambience YouTube Sources (`~/Music` by default)
1. `APOLLO 11 Moon Landing Ambience - Real NASA Radio Chatter` — https://youtu.be/NHC5YXzCk7U
2. `NASA Spaceship Ambience - Real NASA Radio Chatter` — https://youtu.be/x1YoU3VlF6Q
3. `NASA Spaceship Ambience VOL 2 - Real NASA Radio Chatter` — https://youtu.be/cAZpMtl9ZeE
4. `NASA Spaceship Ambience VOL 3 - Real NASA Radio Chatter` — https://youtu.be/UU74MttL97Y
5. `NASA Spaceship Ambience VOL 4 - Real NASA Radio Chatter` — https://youtu.be/7jtOyqaW6S0

Or place your own `.mp3`, `.ogg`, `.wav`, or `.aiff` files into `AudioFolder` and optional custom countdown clips into `Mods/Fluorine/Countdowns/`.

## Building from Source

Requires the `.NET SDK` (`net48` targeting pack / MSBuild) and a Spaceflight Simulator PC installation (`1.6.00.16`) for managed assembly references (`Assembly-CSharp.dll`, `0Harmony.dll`, Unity modules, `Newtonsoft.Json.dll`).

```powershell
dotnet build Fluorine.csproj -c Release -p:GameDir="C:\Path\To\Spaceflight Simulator Game"
```

If `GameDir` exists, the post-build target automatically copies `Fluorine.dll` into `$(GameDir)\Mods\Fluorine\`.

## License

All mod source code, project configuration, and helper scripts are licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE) for full terms. Third-party audio downloaded externally via `scripts/setup_audio.py` or supplied by the user remains subject to its respective source terms / NASA media guidelines.
