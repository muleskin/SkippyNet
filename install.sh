#!/usr/bin/env bash
# Install the .NET 10 SDK (if needed), build Skippy for this machine, and optionally run it as a
# systemd service. Linux (x64, arm64 e.g. Raspberry Pi 4/5 with a 64-bit OS) and macOS.
#
#   ./install.sh                 build into ~/skippy (or --dir DIR)
#   ./install.sh --service       ...and install + start a systemd service "skippy" (Linux, uses sudo)
#   ./install.sh --uninstall     stop and remove the service (files stay)
#
# Re-run it after pulling new code to rebuild; your skippy.env is never overwritten.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJ="$HERE/SkippyNet"
DEST="$HOME/skippy"
SERVICE=0
UNINSTALL=0
PORT=8080

usage() { sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'; exit "${1:-0}"; }
while [ $# -gt 0 ]; do
  case "$1" in
    --dir) DEST="$2"; shift 2 ;;
    --service) SERVICE=1; shift ;;
    --uninstall) UNINSTALL=1; shift ;;
    --port) PORT="$2"; shift 2 ;;
    -h|--help) usage 0 ;;
    *) echo "unknown option: $1" >&2; usage 2 ;;
  esac
done

say() { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
die() { printf '\033[1;31merror:\033[0m %s\n' "$*" >&2; exit 1; }
as_root() { if [ "$(id -u)" -eq 0 ]; then "$@"; else sudo "$@"; fi; }

# ---- uninstall ------------------------------------------------------------------------------
if [ "$UNINSTALL" -eq 1 ]; then
  if [ -f /etc/systemd/system/skippy.service ]; then
    as_root systemctl disable --now skippy || true
    as_root rm -f /etc/systemd/system/skippy.service
    as_root systemctl daemon-reload
    say "service removed (files left in $DEST)"
  else
    say "no skippy service installed"
  fi
  exit 0
fi

# ---- platform -------------------------------------------------------------------------------
case "$(uname -s)" in
  Linux)  OS=linux ;;
  Darwin) OS=osx ;;
  *) die "unsupported OS $(uname -s); on Windows use SkippyNet\publish.ps1 or SkippyNet\install-service.ps1" ;;
esac
case "$(uname -m)" in
  x86_64|amd64) ARCH=x64 ;;
  aarch64|arm64) ARCH=arm64 ;;
  *) die "unsupported CPU $(uname -m) (needs 64-bit x64 or arm64)" ;;
esac
RID="$OS-$ARCH"
[ "$SERVICE" -eq 1 ] && [ "$OS" != linux ] && die "--service is for Linux (systemd)"

# ---- .NET 10 SDK ----------------------------------------------------------------------------
has_sdk() { command -v "$1" >/dev/null 2>&1 && "$1" --list-sdks 2>/dev/null | grep -q '^10\.'; }
DOTNET=""
if has_sdk dotnet; then DOTNET="$(command -v dotnet)"
elif has_sdk "$HOME/.dotnet/dotnet"; then DOTNET="$HOME/.dotnet/dotnet"
else
  say "installing the .NET 10 SDK into ~/.dotnet (no sudo needed)"
  if [ "$OS" = linux ] && ! ldconfig -p 2>/dev/null | grep -q libicu; then
    say "libicu not found: the SDK will run in invariant-globalization mode"
    say "(optional: sudo apt install libicu-dev   or your distro's ICU package)"
  fi
  tmp="$(mktemp)"
  if command -v curl >/dev/null; then curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$tmp"
  elif command -v wget >/dev/null; then wget -qO "$tmp" https://dot.net/v1/dotnet-install.sh
  else die "needs curl or wget to download .NET"; fi
  bash "$tmp" --channel 10.0 --install-dir "$HOME/.dotnet" >/dev/null
  rm -f "$tmp"
  DOTNET="$HOME/.dotnet/dotnet"
  has_sdk "$DOTNET" || die ".NET 10 SDK install failed"
  say "add it to your PATH with:  export DOTNET_ROOT=\$HOME/.dotnet PATH=\$HOME/.dotnet:\$PATH"
fi
export DOTNET_ROOT="$(dirname "$DOTNET")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
if [ "$OS" = linux ] && ! ldconfig -p 2>/dev/null | grep -q libicu; then
  export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
fi
say "using .NET SDK $("$DOTNET" --version) at $DOTNET"

# ---- build ----------------------------------------------------------------------------------
OUT="$PROJ/obj/install/$RID"
rm -rf "$OUT"
say "building Skippy for $RID (first build downloads packages, takes a minute or two)"
"$DOTNET" publish "$PROJ/SkippyNet.csproj" -c Release -f net10.0 -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:DebugType=none -o "$OUT" -v quiet -nologo
[ -x "$OUT/Skippy" ] || die "build produced no Skippy binary in $OUT"

mkdir -p "$DEST"
WAS_RUNNING=0
if [ "$OS" = linux ] && systemctl is-active --quiet skippy 2>/dev/null; then
  WAS_RUNNING=1; as_root systemctl stop skippy
fi
install -m 755 "$OUT/Skippy" "$DEST/skippy"
say "installed $DEST/skippy ($(du -h "$DEST/skippy" | cut -f1))"

ENV_FILE="$DEST/skippy.env"
if [ ! -f "$ENV_FILE" ]; then
  cat > "$ENV_FILE" <<EOF
# Skippy settings (KEY=VALUE). Full list: SkippyNet/README.md. Restart Skippy after editing.
PORT=$PORT
DEMO_BIND=127.0.0.1
# language model: ollama (local, https://ollama.com) or claude (Claude Code CLI on your subscription)
DEMO_LLM=ollama
OLLAMA_URL=http://127.0.0.1:11434
DEMO_MODEL=qwen2.5:7b-instruct
# CLAUDE_EXE=$HOME/.local/bin/claude
# CLAUDE_CODE_OAUTH_TOKEN=      (from: claude setup-token; needed when running as a service)
# speech: the voice server (SkippyNet/voice, needs an NVIDIA GPU). Without it replies are text only.
DEMO_TTS=voice
VOICE_URL=http://127.0.0.1:8775
# spoken replies: on, off, or auto (off when the voice server runs on the CPU); each page has a voice button too
# DEMO_SPEAK=auto
# abilities
# DEMO_HOME_PLACE=Austin, Texas
# DEMO_MUSIC_DIR=$HOME/Music
# HA_URL=http://homeassistant.local:8123
# HA_TOKEN=
# NTFY_URL=https://ntfy.sh/pick-a-long-random-topic-name
EOF
  say "wrote default settings: $ENV_FILE"
else
  say "kept your settings: $ENV_FILE"
fi
# a custom persona next to the binary wins over the built-in one
if [ -f "$HERE/SOUL.MD" ] && [ ! -f "$DEST/SOUL.MD" ]; then cp "$HERE/SOUL.MD" "$DEST/SOUL.MD"; fi

# ---- service --------------------------------------------------------------------------------
if [ "$SERVICE" -eq 1 ]; then
  command -v systemctl >/dev/null || die "systemd not found; run $DEST/skippy serve yourself"
  say "installing systemd service 'skippy' (runs as $USER)"
  unit="$(mktemp)"
  cat > "$unit" <<EOF
[Unit]
Description=Skippy voice companion (SkippyNet)
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
User=$USER
WorkingDirectory=$DEST
ExecStart=$DEST/skippy serve
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
EOF
  as_root install -m 644 "$unit" /etc/systemd/system/skippy.service
  rm -f "$unit"
  as_root systemctl daemon-reload
  as_root systemctl enable --now skippy
  WAS_RUNNING=0
elif [ "$WAS_RUNNING" -eq 1 ]; then
  as_root systemctl start skippy
fi

port="$(grep -E '^\s*PORT\s*=' "$ENV_FILE" | tail -1 | cut -d= -f2 | tr -d ' ')"; port="${port:-8080}"
if [ "$SERVICE" -eq 1 ] || systemctl is-active --quiet skippy 2>/dev/null; then
  for _ in $(seq 1 30); do curl -fs "http://127.0.0.1:$port/healthz" >/dev/null 2>&1 && break; sleep 1; done
  if curl -fs "http://127.0.0.1:$port/healthz" >/dev/null 2>&1; then say "Skippy is running: http://localhost:$port"
  else say "service started but not answering yet; check: journalctl -u skippy -e"; fi
else
  echo
  say "done. Start Skippy with:  cd $DEST && ./skippy serve     then open http://localhost:$port"
  say "or install it as a service:  $0 --service"
fi
