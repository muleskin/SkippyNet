#!/usr/bin/env python3
"""SkippyNet voice server: speech in, speech out, for the Skippy brain.

Endpoints (default http://127.0.0.1:8775):
  POST /synth     JSON {"text": "..."}  -> 16-bit little-endian mono PCM at 24 kHz (XTTS v2)
  POST /asr       raw audio bytes       -> {"text": "..."}  English transcript (faster-whisper)
  GET  /speakers                        -> the voice in use and XTTS's built-in voices
  GET  /healthz                         -> status

Settings come from environment variables, or voice.env next to this file (see
voice.env.example). Pick a built-in XTTS voice with VOICE_SPEAKER, or clone a voice you have
the rights to from one or more reference recordings with VOICE_REF (separate files with ';').

XTTS v2 is released under the Coqui Public Model License (non-commercial use only);
COQUI_TOS_AGREED=1 records that you accept it.
"""
from __future__ import annotations

import asyncio
import io
import logging
import os
import sys
from dataclasses import dataclass, field
from pathlib import Path

HERE = Path(__file__).resolve().parent


def read_settings_file() -> None:
    """Fill in unset environment variables from voice.env (KEY=VALUE, # comments)."""
    path = Path(os.environ.get("VOICE_ENV_FILE") or HERE / "voice.env")
    if not path.is_file():
        return
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        os.environ.setdefault(key.strip(), value.strip().strip("'\""))


HIDDEN = False


def redirect_output_when_hidden() -> None:
    """Started with pythonw (no console), print() and tracebacks would crash; log to a file."""
    global HIDDEN
    if sys.stdout is not None and sys.stderr is not None:
        return
    HIDDEN = True
    target = Path(os.environ.get("VOICE_LOG_FILE", "").strip() or "voice.log")
    if not target.is_absolute():
        target = HERE / target
    sink = open(target, "a", encoding="utf-8", buffering=1)
    sys.stdout = sys.stdout or sink
    sys.stderr = sys.stderr or sink


def expose_cuda_libraries() -> None:
    """On Windows the pip CUDA wheels (nvidia-cublas-cu12, nvidia-cudnn-cu12) keep their DLLs in
    site-packages/nvidia/<lib>/bin, which isn't searched; faster-whisper needs them."""
    if sys.platform != "win32":
        return
    try:
        import nvidia
    except ImportError:
        return
    for root in getattr(nvidia, "__path__", []):
        for dll_dir in Path(root).glob("*/bin"):
            os.add_dll_directory(str(dll_dir))
            os.environ["PATH"] = f"{dll_dir}{os.pathsep}{os.environ.get('PATH', '')}"


read_settings_file()
redirect_output_when_hidden()
expose_cuda_libraries()

import numpy as np  # noqa: E402
import torch  # noqa: E402,F401  (imported first so the CUDA runtime is loaded before TTS)
from aiohttp import web  # noqa: E402
from faster_whisper import WhisperModel  # noqa: E402
from faster_whisper.audio import decode_audio  # noqa: E402
from TTS.api import TTS  # noqa: E402

SAMPLE_RATE = 24000          # XTTS v2 output rate
ASR_RATE = 16000             # Whisper input rate
MAX_SYNTH_CHARS = 1200


def env(name: str, default: str) -> str:
    return os.environ.get(name, default).strip()


@dataclass
class Settings:
    bind: str = field(default_factory=lambda: env("VOICE_BIND", "127.0.0.1"))
    port: int = field(default_factory=lambda: int(env("VOICE_PORT", "8775")))
    device: str = field(default_factory=lambda: env("VOICE_DEVICE", "cuda"))
    asr_model: str = field(default_factory=lambda: env("ASR_MODEL", "small.en"))
    asr_compute: str = field(default_factory=lambda: env("ASR_COMPUTE_TYPE", "float16"))
    asr_max_seconds: int = field(default_factory=lambda: int(env("DEMO_MAX_ASR_SECONDS", "45")))
    speaker: str = field(default_factory=lambda: env("VOICE_SPEAKER", ""))
    references: str = field(default_factory=lambda: env("VOICE_REF", ""))
    language: str = field(default_factory=lambda: env("TTS_LANG", "en"))
    synth_slots: int = field(default_factory=lambda: int(env("DEMO_TTS_CONCURRENCY", "2")))
    asr_slots: int = field(default_factory=lambda: int(env("DEMO_ASR_CONCURRENCY", "3")))
    max_upload: int = field(default_factory=lambda: int(env("DEMO_MAX_AUDIO", str(2 * 1024 * 1024))))
    log_file: str = field(default_factory=lambda: env("VOICE_LOG_FILE", ""))


def reference_paths(spec: str) -> list[Path]:
    """VOICE_REF entries; relative paths are taken from this script's folder."""
    paths = []
    for item in filter(None, (part.strip() for part in spec.split(";"))):
        path = Path(item)
        if not path.is_absolute():
            path = HERE / path
        if not path.is_file():
            raise SystemExit(f"VOICE_REF file not found: {path}")
        paths.append(path)
    return paths


class Voice:
    """The loaded models plus the chosen voice."""

    def __init__(self, cfg: Settings, log: logging.Logger) -> None:
        self.cfg = cfg
        compute = cfg.asr_compute
        if cfg.device == "cpu" and compute in ("float16", "int8_float16"):
            compute = "int8"          # half precision is GPU-only
        log.info("loading Whisper %r on %s (%s)", cfg.asr_model, cfg.device, compute)
        self.whisper = WhisperModel(cfg.asr_model, device=cfg.device, compute_type=compute)
        log.info("loading XTTS v2 on %s", cfg.device)
        self.xtts = TTS(model_name="tts_models/multilingual/multi-dataset/xtts_v2").to(cfg.device)
        self.builtin = sorted(getattr(self.xtts, "speakers", None) or [])

        if cfg.speaker:
            if cfg.speaker not in self.builtin:
                raise SystemExit(f"VOICE_SPEAKER {cfg.speaker!r} is not a built-in XTTS voice. "
                                 f"Choose one of: {', '.join(self.builtin)}")
            self.voice_args = {"speaker": cfg.speaker}
            self.description = f"built-in speaker {cfg.speaker!r}"
        elif cfg.references:
            refs = reference_paths(cfg.references)
            if not refs:
                raise SystemExit("VOICE_REF is set but lists no files")
            self.voice_args = {"speaker_wav": [str(p) for p in refs] if len(refs) > 1 else str(refs[0])}
            self.description = "cloned from " + ", ".join(p.name for p in refs)
        else:
            raise SystemExit("Set VOICE_SPEAKER (a built-in voice) or VOICE_REF (reference recordings).")

    def speak(self, text: str) -> bytes:
        samples = np.asarray(self.xtts.tts(text=text, language=self.cfg.language, **self.voice_args), dtype=np.float32)
        return (np.clip(samples, -1.0, 1.0) * 32767.0).astype("<i2").tobytes()

    def listen(self, audio: bytes) -> str:
        pcm = decode_audio(io.BytesIO(audio), sampling_rate=ASR_RATE)[: self.cfg.asr_max_seconds * ASR_RATE]
        segments, _info = self.whisper.transcribe(pcm, language="en", beam_size=1)
        return " ".join(seg.text for seg in segments).strip()


def build_app(voice: Voice, log: logging.Logger) -> web.Application:
    cfg = voice.cfg
    synth_gate = asyncio.Semaphore(cfg.synth_slots)
    asr_gate = asyncio.Semaphore(cfg.asr_slots)

    async def synth(request: web.Request) -> web.Response:
        try:
            body = await request.json()
            text = str(body.get("text") or "").strip()[:MAX_SYNTH_CHARS]
        except Exception:
            return web.json_response({"error": "expected JSON {\"text\": ...}"}, status=400)
        if not text:
            return web.json_response({"error": "no text"}, status=400)
        async with synth_gate:
            try:
                pcm = await asyncio.to_thread(voice.speak, text)
            except Exception as exc:
                log.warning("synthesis failed: %s", exc)
                return web.json_response({"error": "synthesis failed"}, status=500)
        return web.Response(body=pcm, content_type="audio/L16",
                            headers={"X-Sample-Rate": str(SAMPLE_RATE), "Cache-Control": "no-store"})

    async def asr(request: web.Request) -> web.Response:
        audio = await request.read()
        if not audio:
            return web.json_response({"error": "no audio"}, status=400)
        async with asr_gate:
            try:
                text = await asyncio.to_thread(voice.listen, audio)
            except Exception as exc:
                log.warning("transcription failed: %s", exc)
                return web.json_response({"error": "transcription failed"}, status=500)
        return web.json_response({"text": text})

    async def speakers(_request: web.Request) -> web.Response:
        return web.json_response({"speaker": cfg.speaker or None, "speakers": voice.builtin})

    async def healthz(_request: web.Request) -> web.Response:
        return web.json_response({"ok": True, "voice": voice.description, "device": cfg.device, "asr_model": cfg.asr_model,
                                  "tts_slots": cfg.synth_slots})

    app = web.Application(client_max_size=cfg.max_upload)
    app.add_routes([
        web.post("/synth", synth),
        web.post("/asr", asr),
        web.get("/speakers", speakers),
        web.get("/healthz", healthz),
    ])
    return app


def main() -> None:
    cfg = Settings()
    handlers: list[logging.Handler] = [logging.StreamHandler()]
    if cfg.log_file and not HIDDEN:     # hidden: stderr already is the log file
        log_path = Path(cfg.log_file) if Path(cfg.log_file).is_absolute() else HERE / cfg.log_file
        handlers.append(logging.FileHandler(log_path, encoding="utf-8"))
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s", handlers=handlers)
    log = logging.getLogger("skippy.voice")

    voice = Voice(cfg, log)
    log.info("ready: voice %s, %d synth / %d asr at a time", voice.description, cfg.synth_slots, cfg.asr_slots)
    log.info("listening on http://%s:%d", cfg.bind, cfg.port)
    web.run_app(build_app(voice, log), host=cfg.bind, port=cfg.port, print=None)


if __name__ == "__main__":
    main()
