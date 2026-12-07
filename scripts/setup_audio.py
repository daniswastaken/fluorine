"""
Download and loudness-normalize real NASA radio chatter & liftoff countdown audio
for Fluorine (Spaceflight Simulator mod) using yt-dlp and ffmpeg.

All tracks are mastered to -16.0 LUFS integrated loudness, -1.5 dBTP true peak,
and controlled loudness range (LRA) in CBR 192 kbps MP3 (44.1 kHz stereo) so
chatter and liftoff countdowns share a consistent playback volume.

Usage:
    python scripts/setup_audio.py --all
    python scripts/setup_audio.py --countdowns-only --countdowns-dir "C:\\Path\\To\\Mods\\Fluorine\\Countdowns"
    python scripts/setup_audio.py --chatter-only --music-dir "C:\\Users\\You\\Music"
"""

import argparse
from concurrent.futures import ThreadPoolExecutor, as_completed
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

DEFAULT_GAME_DIR = r"C:\Games\Spaceflight Simulator Game"

COUNTDOWN_SOURCES = [
    {
        "file": "01_Apollo_08_1968.mp3",
        "title": "Apollo 8 (1968)",
        "url": "https://www.youtube.com/watch?v=fWJDVLHslds",
        "start": 126.24,
        "raw_t0": 248.24,
        "end": 270.24,
    },
    {
        "file": "02_Apollo_11_1969.mp3",
        "title": "Apollo 11 (1969)",
        "url": "https://www.youtube.com/watch?v=3eEfB0jTDYQ",
        "start": 497.60,
        "raw_t0": 619.60,
        "end": 641.60,
    },
    {
        "file": "03_Apollo_15_1971.mp3",
        "title": "Apollo 15 (1971)",
        "url": "https://www.youtube.com/watch?v=bvVtckdfmTE",
        "start": 2038.26,
        "raw_t0": 2160.26,
        "end": 2180.26,
    },
    {
        "file": "04_Apollo_17_1972.mp3",
        "title": "Apollo 17 (1972)",
        "url": "https://www.youtube.com/watch?v=nCQ1uVad5EI",
        "start": 0.00,
        "raw_t0": 45.64,
        "end": 67.64,
    },
    {
        "file": "05_STS_129_Atlantis_2009.mp3",
        "title": "STS-129 Atlantis (2009)",
        "url": "https://www.youtube.com/watch?v=zsJpUCWfyPE",
        "start": 0.00,
        "raw_t0": 94.08,
        "end": 116.08,
    },
    {
        "file": "06_STS_131_Discovery_2010.mp3",
        "title": "STS-131 Discovery (2010)",
        "url": "https://www.youtube.com/watch?v=_NeCvBCZbC8",
        "start": 42.40,
        "raw_t0": 164.40,
        "end": 186.40,
    },
    {
        "file": "07_STS_133_Discovery_2011.mp3",
        "title": "STS-133 Discovery (2011)",
        "url": "https://www.youtube.com/watch?v=pAGYsqfXkyA",
        "start": 45.36,
        "raw_t0": 227.36,
        "end": 249.36,
    },
    {
        "file": "08_STS_134_Endeavour_2011.mp3",
        "title": "STS-134 Endeavour (2011)",
        "url": "https://www.youtube.com/watch?v=ShRa2RG2KDI",
        "start": 477.26,
        "raw_t0": 599.26,
        "end": 621.26,
    },
    {
        "file": "09_STS_135_Atlantis_2011.mp3",
        "title": "STS-135 Atlantis (2011)",
        "url": "https://www.youtube.com/watch?v=7_SNFrTr_oo",
        "start": 1115.50,
        "raw_t0": 1147.50,
        "end": 1168.50,
    },
    {
        "file": "10_Artemis_I_2022.mp3",
        "title": "Artemis I SLS (2022)",
        "url": "https://www.youtube.com/watch?v=CdTnwmLMaDY",
        "start": 30.50,
        "raw_t0": 152.50,
        "end": 174.50,
    },
    {
        "file": "11_Artemis_II_2026.mp3",
        "title": "Artemis II SLS (2026)",
        "url": "https://www.youtube.com/watch?v=EO8Pse8ns2Q",
        "start": 0.00,
        "raw_t0": 61.36,
        "end": 82.36,
    },
]

CHATTER_SOURCES = [
    {
        "file": "APOLLO 11 Moon Landing Ambience - Real NASA Radio Chatter.mp3",
        "title": "APOLLO 11 Moon Landing Ambience - Real NASA Radio Chatter",
        "url": "https://youtu.be/NHC5YXzCk7U",
    },
    {
        "file": "NASA Spaceship Ambience - Real NASA Radio Chatter.mp3",
        "title": "NASA Spaceship Ambience - Real NASA Radio Chatter",
        "url": "https://youtu.be/x1YoU3VlF6Q",
    },
    {
        "file": "NASA Spaceship Ambience VOL 2 - Real NASA Radio Chatter.mp3",
        "title": "NASA Spaceship Ambience VOL 2 - Real NASA Radio Chatter",
        "url": "https://youtu.be/cAZpMtl9ZeE",
    },
    {
        "file": "NASA Spaceship Ambience VOL 3 - Real NASA Radio Chatter.mp3",
        "title": "NASA Spaceship Ambience VOL 3 - Real NASA Radio Chatter",
        "url": "https://youtu.be/UU74MttL97Y",
    },
    {
        "file": "NASA Spaceship Ambience VOL 4 - Real NASA Radio Chatter.mp3",
        "title": "NASA Spaceship Ambience VOL 4 - Real NASA Radio Chatter",
        "url": "https://youtu.be/7jtOyqaW6S0",
    },
]


def check_dependencies():
    for tool in ("yt-dlp", "ffmpeg", "ffprobe"):
        if not shutil.which(tool):
            raise RuntimeError(f"Required tool '{tool}' was not found on PATH.")


def probe_duration(path):
    p = subprocess.run(
        [
            "ffprobe",
            "-v", "error",
            "-show_entries", "format=duration",
            "-of", "csv=p=0",
            path,
        ],
        capture_output=True, text=True, check=True,
    )
    return float(p.stdout.strip())


def download_best_audio(url, raw_dir, stem):
    for name in os.listdir(raw_dir):
        if name.startswith(stem + ".") and not name.endswith(".part"):
            return os.path.join(raw_dir, name)

    out_tmpl = os.path.join(raw_dir, f"{stem}.%(ext)s")
    subprocess.run(
        [
            "yt-dlp",
            "-f", "bestaudio/best",
            "--no-playlist",
            "--no-warnings",
            "-o", out_tmpl,
            url,
        ],
        check=True,
    )
    for name in os.listdir(raw_dir):
        if name.startswith(stem + ".") and not name.endswith(".part"):
            return os.path.join(raw_dir, name)
    raise RuntimeError(f"Downloaded audio missing for {url}")


def measure_loudness(path, filter_prefix=None, trim_args=None):
    af = "loudnorm=I=-16:TP=-1.5:LRA=5:print_format=json"
    if filter_prefix:
        af = f"{filter_prefix},{af}"
    cmd = ["ffmpeg"]
    if trim_args:
        cmd.extend(trim_args)
    cmd.extend(["-i", path, "-vn", "-af", af, "-f", "null", "-"])
    p = subprocess.run(cmd, capture_output=True, text=True, check=True)
    matches = re.findall(r"\{[^{}]*\"input_i\"[^{}]*\}", p.stderr, re.S)
    if not matches:
        raise RuntimeError(f"Failed to parse loudnorm metrics for {path}")
    return json.loads(matches[-1])


def master_audio(src_path, dst_path, kind, title, trim_start=None, trim_end=None):
    trim_args = None
    if trim_start is not None and trim_end is not None:
        trim_args = ["-ss", f"{trim_start:.3f}", "-to", f"{trim_end:.3f}"]
        expected_dur = trim_end - trim_start
    else:
        expected_dur = probe_duration(src_path)

    raw_stats = measure_loudness(src_path, trim_args=trim_args)
    raw_i = float(raw_stats["input_i"])
    pre_db = max(-20.0, min(24.0, -16.0 - raw_i))

    if kind == "countdown":
        fade_out_st = max(0.5, expected_dur - 1.8)
        dyn_chain = (
            f"volume={pre_db:.2f}dB,"
            f"highpass=f=40,"
            f"dynaudnorm=f=500:g=31:p=0.85:m=4.5:s=10:n=1,"
            f"acompressor=threshold=-20dB:ratio=3.5:attack=15:release=250:knee=6:makeup=2dB,"
            f"alimiter=limit=-1.5dB:attack=5:release=80,"
            f"afade=t=in:st=0:d=0.15,"
            f"afade=t=out:st={fade_out_st:.3f}:d=1.8"
        )
    else:
        dyn_chain = (
            f"volume={pre_db:.2f}dB,"
            f"highpass=f=40,"
            f"dynaudnorm=f=500:g=31:p=0.85:m=3.5:s=12:n=1,"
            f"acompressor=threshold=-20dB:ratio=3:attack=15:release=250:knee=6:makeup=1.5dB,"
            f"alimiter=limit=-1.5dB:attack=5:release=80"
        )

    pass1 = measure_loudness(src_path, filter_prefix=dyn_chain, trim_args=trim_args)
    pass2_af = (
        f"{dyn_chain},"
        f"loudnorm=I=-16:TP=-1.5:LRA=5:"
        f"measured_I={pass1['input_i']}:measured_TP={pass1['input_tp']}:"
        f"measured_LRA={pass1['input_lra']}:measured_thresh={pass1['input_thresh']}:"
        f"offset={pass1['target_offset']}:linear=true"
    )
    if kind == "countdown":
        tail_st = max(0.5, expected_dur - 1.5)
        pass2_af = f"{pass2_af},afade=t=in:st=0:d=0.10,afade=t=out:st={tail_st:.3f}:d=1.5"

    tmp_out = dst_path + ".tmp.mp3"
    cmd = ["ffmpeg", "-y"]
    if trim_args:
        cmd.extend(trim_args)
    cmd.extend([
        "-i", src_path,
        "-vn",
        "-af", pass2_af,
        "-c:a", "libmp3lame",
        "-b:a", "192k",
        "-ar", "44100",
        "-ac", "2",
        "-id3v2_version", "3",
        "-metadata", f"title={title}",
        "-metadata", "artist=NASA",
        tmp_out,
    ])
    subprocess.run(cmd, capture_output=True, text=True, check=True)
    os.replace(tmp_out, dst_path)
    return probe_duration(dst_path)


def setup_countdowns(out_dir, raw_dir, workers, overwrite):
    os.makedirs(out_dir, exist_ok=True)
    manifest_entries = []

    def work(idx, src):
        out_path = os.path.join(out_dir, src["file"])
        t0_rel = round(src["raw_t0"] - src["start"], 3)
        if os.path.exists(out_path) and not overwrite:
            dur = probe_duration(out_path)
            return idx, out_path, dur, t0_rel, True
        raw_path = download_best_audio(src["url"], raw_dir, f"cd_{idx:02d}")
        dur = master_audio(
            raw_path,
            out_path,
            kind="countdown",
            title=f"{src['title']} Launch Countdown",
            trim_start=src["start"],
            trim_end=src["end"],
        )
        return idx, out_path, dur, t0_rel, False

    results = [None] * len(COUNTDOWN_SOURCES)
    with ThreadPoolExecutor(max_workers=workers) as pool:
        futs = {pool.submit(work, i, s): (i, s) for i, s in enumerate(COUNTDOWN_SOURCES)}
        for fut in as_completed(futs):
            i, s = futs[fut]
            idx, out_path, dur, t0_rel, skipped = fut.result()
            results[idx] = {
                "file": s["file"],
                "title": s["title"],
                "tZeroSeconds": t0_rel,
                "endSeconds": round(dur, 2),
                "source": s["url"],
            }
            tag = "SKIP" if skipped else "OK"
            print(f"[countdown {tag}] {s['file']} -> T0={t0_rel}s dur={dur:.2f}s", flush=True)

    manifest_entries = [r for r in results if r is not None]
    manifest_path = os.path.join(out_dir, "countdowns.json")
    with open(manifest_path, "w", encoding="utf-8") as f:
        json.dump({"version": 1, "clips": manifest_entries}, f, indent=2)
    print(f"Wrote countdown manifest: {manifest_path} ({len(manifest_entries)} clips)")


def setup_chatter(out_dir, raw_dir, workers, overwrite):
    os.makedirs(out_dir, exist_ok=True)

    def work(idx, src):
        out_path = os.path.join(out_dir, src["file"])
        if os.path.exists(out_path) and not overwrite:
            return src["file"], probe_duration(out_path), True
        raw_path = download_best_audio(src["url"], raw_dir, f"chatter_{idx:02d}")
        dur = master_audio(raw_path, out_path, kind="chatter", title=src["title"])
        return src["file"], dur, False

    with ThreadPoolExecutor(max_workers=workers) as pool:
        futs = {pool.submit(work, i, s): s for i, s in enumerate(CHATTER_SOURCES)}
        for fut in as_completed(futs):
            name, dur, skipped = fut.result()
            tag = "SKIP" if skipped else "OK"
            print(f"[chatter {tag}] {name} -> dur={dur:.2f}s", flush=True)


def main():
    default_music = os.path.join(os.path.expanduser("~"), "Music")
    default_cd = os.path.join(DEFAULT_GAME_DIR, "Mods", "Fluorine", "Countdowns")

    parser = argparse.ArgumentParser(description="Download and normalize NASA audio packs for Fluorine.")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--all", action="store_true", help="Fetch and normalize both countdowns and chatter ambience (default).")
    group.add_argument("--countdowns-only", action="store_true", help="Only fetch and normalize the 11 countdown clips.")
    group.add_argument("--chatter-only", action="store_true", help="Only fetch and normalize the 5 NASA chatter ambience tracks.")
    parser.add_argument("--countdowns-dir", default=default_cd, help=f"Output folder for Countdowns (default: {default_cd})")
    parser.add_argument("--music-dir", default=default_music, help=f"Output folder for background chatter MP3s (default: {default_music})")
    parser.add_argument("--workers", type=int, default=4, help="Parallel worker count (default: 4)")
    parser.add_argument("--overwrite", action="store_true", help="Re-download and re-master existing output MP3s.")
    args = parser.parse_args()

    check_dependencies()

    do_countdowns = not args.chatter_only
    do_chatter = not args.countdowns_only

    with tempfile.TemporaryDirectory(prefix="fluorine_audio_") as raw_dir:
        if do_countdowns:
            setup_countdowns(args.countdowns_dir, raw_dir, args.workers, args.overwrite)
        if do_chatter:
            setup_chatter(args.music_dir, raw_dir, args.workers, args.overwrite)


if __name__ == "__main__":
    main()
