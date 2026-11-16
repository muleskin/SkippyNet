# Skippy (SkippyNet brain) in a container, serving plain HTTP on :8080.
# TLS is terminated in front of it (see docker-compose.yml: Traefik + Let's Encrypt).
#   docker compose up -d --build

# ---- build: self-contained single-file binary (web page and SOUL.MD built in) ----------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY SkippyNet/SkippyNet.csproj SkippyNet/
RUN RID=linux-$([ "$TARGETARCH" = "arm64" ] && echo arm64 || echo x64) \
 && dotnet restore SkippyNet/SkippyNet.csproj -r "$RID"
COPY SOUL.MD ./
COPY SkippyNet/ SkippyNet/
RUN RID=linux-$([ "$TARGETARCH" = "arm64" ] && echo arm64 || echo x64) \
 && dotnet publish SkippyNet/SkippyNet.csproj -c Release -f net10.0 -r "$RID" --self-contained true \
      -p:PublishSingleFile=true -p:DebugType=none -o /out \
 && chmod +x /out/Skippy

# ---- runtime ----------------------------------------------------------------------------------
# Node is only here for the optional DEMO_LLM=claude backend (the Claude Code CLI is an npm package).
FROM node:22-bookworm-slim
ARG CLAUDE_CODE_VERSION=latest

RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl tini tzdata \
 && rm -rf /var/lib/apt/lists/* \
 && npm install -g "@anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}" \
 && npm cache clean --force

RUN useradd --create-home --home-dir /home/skippy --shell /bin/bash skippy \
 && mkdir -p /app /data/state \
 && chown -R skippy:skippy /app /data

COPY --from=build --chown=skippy:skippy /out/Skippy /app/Skippy

# Settings come from the environment (compose env_file); /data keeps timers, alarms and Spotify tokens.
ENV PORT=8080 \
    DEMO_BIND=0.0.0.0 \
    DEMO_STATE_DIR=/data/state \
    DEMO_CLIENT_IP_HEADER=X-Forwarded-For \
    DOTNET_BUNDLE_EXTRACT_BASE_DIR=/app/.net \
    HOME=/home/skippy

USER skippy
WORKDIR /app
VOLUME ["/data"]
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
  CMD curl -fs http://127.0.0.1:8080/healthz || exit 1

# tini reaps the claude CLI processes the brain spawns
ENTRYPOINT ["/usr/bin/tini", "--", "/app/Skippy"]
CMD ["serve"]
