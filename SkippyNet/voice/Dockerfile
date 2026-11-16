# SkippyNet voice server (XTTS v2 + faster-whisper) on CPU, for machines without an NVIDIA GPU.
# Built and started by ../../docker-compose.yml (service skippy-voice). Models download on first
# start into the /home/voice volume (about 2 GB), so the first start takes several minutes.
FROM python:3.12-slim-bookworm

RUN useradd --create-home --home-dir /home/voice --user-group skippyvoice
WORKDIR /app

# CPU PyTorch first (the CUDA build is ~3 GB more), then the rest without the CUDA libraries.
COPY requirements.txt ./
RUN pip install --no-cache-dir torch==2.8.0 torchaudio==2.8.0 --index-url https://download.pytorch.org/whl/cpu \
 && grep -v '^nvidia-' requirements.txt > /tmp/req.txt \
 && pip install --no-cache-dir -r /tmp/req.txt \
 && rm /tmp/req.txt

COPY voice_server.py ./

ENV VOICE_BIND=0.0.0.0 \
    VOICE_PORT=8775 \
    VOICE_DEVICE=cpu \
    ASR_COMPUTE_TYPE=int8 \
    ASR_MODEL=base.en \
    DEMO_TTS_CONCURRENCY=1 \
    PYTHONUNBUFFERED=1 \
    HOME=/home/voice

USER skippyvoice
EXPOSE 8775
HEALTHCHECK --interval=30s --timeout=5s --start-period=15m --retries=3 \
  CMD python -c "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8775/healthz', timeout=4)"

CMD ["python", "voice_server.py"]
