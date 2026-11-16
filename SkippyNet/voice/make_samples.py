#!/usr/bin/env python3
"""Render one line in several XTTS v2 voices so you can pick a voice by ear.

    .venv\\Scripts\\python.exe make_samples.py [--out samples] [--text "..."] [speaker ...]
    .venv\\Scripts\\python.exe make_samples.py --ref my1.mp3 --ref my2.mp3 [--combined]

Built-in speakers -> <out>/<Speaker_Name>.wav. With --ref (a recording of a voice you have the
right to use; mp3/wav/etc.) each file is cloned on its own -> <out>/ref_<file>.wav, and with
--combined all refs together -> <out>/ref_combined.wav. 24 kHz mono. Loads its own XTTS copy on
the GPU (~2 GB).
"""
import argparse
import os
import tempfile
import wave

import numpy as np

os.environ.setdefault("COQUI_TOS_AGREED", "1")
import av  # noqa: E402
from TTS.api import TTS  # noqa: E402

DEFAULT_SPEAKERS = [
    "Damien Black", "Viktor Menelaos", "Craig Gutsy", "Andrew Chipper", "Baldur Sanjin",
    "Royston Min", "Aaron Dreschner", "Ludvig Milivoj", "Torcull Diarmuid", "Dionisio Schuyler",
]
DEFAULT_TEXT = ("Oh, look, the monkey wants a voice demonstration. Fine. "
                "Prepare to be amazed, because my vocal cords are as magnificent as the rest of me.")

ap = argparse.ArgumentParser()
ap.add_argument("--out", default="samples")
ap.add_argument("--text", default=DEFAULT_TEXT)
ap.add_argument("--ref", action="append", default=[], help="reference recording to clone (repeatable)")
ap.add_argument("--combined", action="store_true", help="also clone from all --ref files together")
ap.add_argument("speakers", nargs="*")
args = ap.parse_args()


def to_wav(src: str, dst: str) -> None:
    """Decode any audio file to 24 kHz mono 16-bit WAV for XTTS conditioning."""
    rs = av.AudioResampler(format="s16", layout="mono", rate=24000)
    with av.open(src) as c, wave.open(dst, "wb") as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(24000)
        for frame in c.decode(audio=0):
            for f in rs.resample(frame):
                w.writeframes(f.to_ndarray().tobytes())
        for f in rs.resample(None):
            w.writeframes(f.to_ndarray().tobytes())


def save(path: str, wav) -> None:
    arr = np.clip(np.asarray(wav, dtype=np.float32), -1, 1)
    with wave.open(path, "wb") as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(24000)
        w.writeframes((arr * 32767).astype("<i2").tobytes())
    print(f"wrote {path} ({len(arr) / 24000:.1f}s)")


tts = TTS(model_name="tts_models/multilingual/multi-dataset/xtts_v2").to("cuda")
os.makedirs(args.out, exist_ok=True)

if args.ref:
    with tempfile.TemporaryDirectory() as tmp:
        refs = []
        for r in args.ref:
            w = os.path.join(tmp, os.path.splitext(os.path.basename(r))[0] + ".wav")
            to_wav(r, w)
            refs.append(w)
            save(os.path.join(args.out, "ref_" + os.path.basename(w)),
                 tts.tts(text=args.text, speaker_wav=w, language="en"))
        if args.combined and len(refs) > 1:
            save(os.path.join(args.out, "ref_combined.wav"), tts.tts(text=args.text, speaker_wav=refs, language="en"))
else:
    for spk in args.speakers or DEFAULT_SPEAKERS:
        save(os.path.join(args.out, spk.replace(" ", "_") + ".wav"), tts.tts(text=args.text, speaker=spk, language="en"))
