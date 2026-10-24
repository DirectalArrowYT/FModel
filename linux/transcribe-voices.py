#!/usr/bin/env python3
"""Add what each voice line actually says to fmcli's audio export.

For every wav listed in <sheet>.files.json (written by `fmcli <game> audio`), run speech-to-text and match the
result against the game's own subtitle lines from <sheet>.manifest.json. Each row gets:
  heard          what Whisper transcribed ("" for grunts and breaths)
  subtitle_key   best matching official line id (e.g. VoPl039_Atk_001), or null when nothing matched well
  subtitle_text  that line's text
  match          similarity 0..1 between heard and subtitle_text

Usage (venv with faster-whisper: /mnt/OneForAll/tools/whisper-venv):
  transcribe-voices.py <export dir>/VoPl39 [--model small.en] [--device cpu|cuda]
"""
import argparse
import difflib
import json
import re
import wave
from pathlib import Path

import numpy as np
from faster_whisper import WhisperModel


def load_16k(path):
    """16-bit PCM wav -> mono float32 at 16 kHz (Whisper's input), without PyAV."""
    with wave.open(str(path)) as w:
        rate, channels = w.getframerate(), w.getnchannels()
        pcm = np.frombuffer(w.readframes(w.getnframes()), dtype="<i2").astype(np.float32) / 32768.0
    pcm = pcm.reshape(-1, channels).mean(axis=1)
    n = int(len(pcm) * 16000 / rate)
    return np.interp(np.linspace(0, len(pcm) - 1, n), np.arange(len(pcm)), pcm).astype(np.float32)


def normalize(text):
    return re.sub(r"[^a-z0-9' ]+", " ", text.lower()).split()


def best_subtitle(heard, subtitles):
    words = normalize(heard)
    if not words:
        return None, None, 0.0
    best = (None, None, 0.0)
    for key, text in subtitles.items():
        ratio = difflib.SequenceMatcher(None, words, normalize(text)).ratio()
        if ratio > best[2]:
            best = (key, text, ratio)
    return best


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("sheet_dir", type=Path)
    ap.add_argument("--model", default="small.en")
    ap.add_argument("--device", default="cpu")
    ap.add_argument("--min-match", type=float, default=0.5)
    ap.add_argument("--retranscribe", action="store_true")
    args = ap.parse_args()

    name = args.sheet_dir.name
    files_path = args.sheet_dir / f"{name}.files.json"
    manifest = json.loads((args.sheet_dir / f"{name}.manifest.json").read_text())
    rows = json.loads(files_path.read_text())
    subtitles = dict(manifest.get("subtitles") or {})
    # Entrance, victory and chat lines aren't in the in-battle subtitle table; they come from the voice sets.
    for vs in manifest.get("voice_sets") or []:
        for line in vs.get("lines") or []:
            if line.get("text"):
                subtitles.setdefault(line["key"], line["text"])

    model = None
    # Rows that already have "heard" from an earlier run are only re-matched (use --retranscribe to redo them).
    cache = {} if args.retranscribe else {r["waveform_id"]: r["heard"] for r in rows if "heard" in r}
    for wid, heard in list(cache.items()):
        cache[wid] = (heard, *best_subtitle(heard, subtitles))
    for row in rows:
        wid = row.get("waveform_id")
        if wid not in cache:
            model = model or WhisperModel(args.model, device=args.device, compute_type="int8" if args.device == "cpu" else "float16")
            segments, _ = model.transcribe(load_16k(args.sheet_dir / row["file"]), language="en", beam_size=5,
                                           condition_on_previous_text=False, vad_filter=False)
            # Whisper invents words for short grunts; drop segments it thinks are not speech.
            heard = " ".join(s.text.strip() for s in segments if s.no_speech_prob < 0.6).strip()
            cache[wid] = (heard, *best_subtitle(heard, subtitles))
        heard, key, text, ratio = cache[wid]
        matched = ratio >= args.min_match
        row["heard"] = heard
        row["subtitle_key"] = key if matched else None
        row["subtitle_text"] = text if matched else None
        row["match"] = round(ratio, 2)
        print(f"{row['file']}: {heard!r} -> {key if matched else '-'} ({ratio:.2f})")

    files_path.write_text(json.dumps(rows, indent=2, ensure_ascii=False))
    matched = sum(1 for r in rows if r["subtitle_key"])
    print(f"{matched}/{len(rows)} files matched to a subtitle line; wrote {files_path}")


if __name__ == "__main__":
    main()
