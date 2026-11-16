# SkippyNet

A voice companion in a shiny beer can. You talk, Skippy answers out loud with a lot of attitude, and he can
also set timers, check the weather, look things up, play music and switch lights. It's a single .NET 10
program (`Skippy.exe`) with a browser front end, plus an optional Python voice server for a GPU voice.

> **Fan project.** Skippy is a character created by Craig Alanson for the *Expeditionary Force* novels and
> voiced in the audiobooks by R.C. Bray. SkippyNet is unofficial, non-commercial and for personal use; nobody
> involved with the books made or endorses it. No book text, audio or artwork is included. If you enjoy
> Skippy, buy the books: [craigalanson.com](https://www.craigalanson.com/).

Inspired by [flyersa/skippy-demo](https://github.com/flyersa/skippy-demo).

## What's in it

| Part | What it does |
|---|---|
| `Skippy serve` | the brain: web page, conversation loop, speech in and out, abilities (`BrainServer.cs`, `Abilities.cs`) |
| `Skippy agent` | Windows tray app that rings timers and plays music with no page open (`Agent.cs`) |
| `Skippy rag-ingest` / `rag-serve` | optional: build a search index from PDFs **you own** and let Skippy draw on it |
| `Skippy gen-bridges` | render the short filler lines played while a reply is on its way |
| `web/` | the page: a shiny can with a particle orb, always-on listening, captions, timers, music |
| `voice/` | Python voice server: XTTS v2 text-to-speech + faster-whisper speech-to-text on a CUDA GPU |
| `SOUL.MD` | the persona; it is the whole system prompt, so edit it to change how Skippy behaves |

## Quick start (Windows)

You need the .NET 10 SDK and a language model: either [Ollama](https://ollama.com) or a Claude Pro/Max
subscription with the Claude Code CLI.

```powershell
cd SkippyNet
dotnet build -c Release

# typed chat with a local Windows voice, no GPU needed:
$env:DEMO_TTS = "sapi"
$env:DEMO_MODEL = "qwen2.5:7b-instruct"        # any Ollama chat model you have pulled
dotnet run -c Release -f net10.0-windows10.0.19041.0 -- serve
```

Open http://localhost:8080. The microphone only works on `localhost` or over HTTPS.

## Quick start (Linux and macOS)

From the repository root:

```bash
./install.sh              # installs the .NET 10 SDK into ~/.dotnet if needed, builds Skippy into ~/skippy
cd ~/skippy && ./skippy serve      # then open http://localhost:8080
./install.sh --service    # Linux: also install and start a systemd service "skippy" (asks for sudo)
```

It picks x64 or arm64 (Raspberry Pi 4/5 with a 64-bit OS) automatically. Settings are in `~/skippy/skippy.env`
(created once, never overwritten); `--dir DIR` installs somewhere else, `--uninstall` removes the service.
Re-run it after pulling new code to rebuild.

## Single-file builds (Windows and Linux)

`.\publish.ps1` builds one self-contained file per platform into `dist\`, with the .NET runtime, the web page
and `SOUL.MD` built in:

| File | Runs on |
|---|---|
| `Skippy-win-x64.exe` | Windows 10/11, 64-bit (includes the tray agent) |
| `skippy-linux-x64` | 64-bit Intel/AMD Linux |
| `skippy-linux-arm64` | 64-bit ARM Linux, e.g. Raspberry Pi 4/5 with a 64-bit OS |

Run it anywhere (`chmod +x` first on Linux): `./skippy-linux-x64 serve`. Settings go in a `skippy.env` next to
the file; a `web` folder or `SOUL.MD` next to it overrides the built-in copy. On Linux there's no Windows voice
(`DEMO_TTS=sapi`) and no tray agent: use the voice server or go without speech, and the page rings alerts and
plays music itself. Under systemd it runs as a `Type=notify` service.

## The language model

| Variable | Default | Meaning |
|---|---|---|
| `DEMO_LLM` | `ollama` | `ollama` or `claude` |
| `OLLAMA_URL` | `http://localhost:11434` | Ollama server |
| `DEMO_MODEL` | `qwen2.5:32b-instruct-q5_K_M` | Ollama model |
| `CLAUDE_EXE` | `claude` | path to the Claude Code CLI (give the full path for the service) |
| `CLAUDE_MODEL` | `claude-opus-5-5` | model for `claude -p` |
| `CLAUDE_EFFORT` | `low` | `--effort`; low keeps spoken replies quick |
| `CLAUDE_TIMEOUT` | `90` | seconds before a turn is abandoned |
| `CLAUDE_CONFIG_DIR_SKIPPY` | _(CLI default)_ | a separate Claude Code config folder for Skippy |
| `CLAUDE_CODE_OAUTH_TOKEN` | | subscription token from `claude setup-token` (needed by the service) |
| `CLAUDE_WEB` | `1` | let the Claude backend use web search for questions about current events |

With `DEMO_LLM=claude` each reply runs the Claude Code CLI headless (`claude -p`) with no tools except web
search, no MCP servers, no settings files and no saved session, so it uses your subscription instead of API
billing. Run as yourself, the CLI's own login is enough. A Windows service can't see your login: run
`claude setup-token`, put the token in `skippy.env`, and keep `ANTHROPIC_API_KEY` unset.

## Voice

`DEMO_TTS=voice` (default) uses the voice server at `VOICE_URL`; `DEMO_TTS=sapi` uses a local Windows voice
(`DEMO_SAPI_VOICE`, `DEMO_SAPI_RATE`). If speech fails, replies still appear as text.

**Turning speech off:** the **voice** button at the top of the page switches spoken replies off or on for that
browser. Off, the brain skips the voice entirely, so replies appear as text straight away, and timers just chime.
The default for browsers that haven't chosen is `DEMO_SPEAK`: `on`, `off`, or `auto` (the default), which is
off when the voice server runs on the CPU (`VOICE_DEVICE=cpu`), where XTTS takes several seconds per sentence.

The voice server (`voice/`) needs Python 3.12 and an NVIDIA GPU:

```powershell
cd voice
uv venv --python 3.12 .venv
uv pip install --python .venv\Scripts\python.exe -r requirements.txt   # see the file for the CUDA torch step
copy voice.env.example voice.env
.venv\Scripts\python.exe voice_server.py     # first run downloads XTTS v2 and Whisper small.en
```

Pick one of XTTS v2's built-in voices with `VOICE_SPEAKER` (`GET /speakers` lists them; `make_samples.py`
renders a line in several so you can choose by ear), or clone a voice from your own recordings with
`VOICE_REF=refs/a.wav;refs/b.wav`. **Only clone a voice you have the right to use.** XTTS v2 is under the
Coqui Public Model License (non-commercial); `COQUI_TOS_AGREED=1` in `voice.env` accepts it. To start it hidden
at logon, put a shortcut to `.venv\Scripts\pythonw.exe voice_server.py` (start in `voice\`) in your Startup
folder.

## Abilities

Skippy acts on what you ask: the model ends a reply with hidden action lines (`<<do {...}>>`) that
`Abilities.cs` removes from the spoken text and carries out. This works with both model backends.

| Ability | Try | Needs |
|---|---|---|
| Timers, alarms, reminders | "set a pasta timer for 10 minutes", "wake me at 7:30", "remind me at 5 to call Sam", "cancel the pasta timer" | nothing; kept in `state\alerts.json` |
| Weather | "what's the weather tomorrow?", "weather in Chicago" | nothing (Open-Meteo); `DEMO_HOME_PLACE` for "home" |
| Web lookups | "who won the game last night?" | `DEMO_LLM=claude` |
| Internet radio | "play some jazz radio" | nothing (radio-browser.info) |
| Music library | "play some Fleetwood Mac" | `DEMO_MUSIC_DIR` (folders, `;`-separated) |
| Spotify | "play Hotel California on Spotify" | Spotify Premium and a Spotify developer app |
| Amazon Music, SiriusXM, YouTube Music | "open Amazon Music" | nothing; shows a button to open their web player (no public control API) |
| Smart home | "turn off the kitchen light" | Home Assistant: `HA_URL` + `HA_TOKEN` |

| Variable | Default | Meaning |
|---|---|---|
| `DEMO_HOME_PLACE` | _(none)_ | home for weather, e.g. `Austin, Texas` |
| `DEMO_UNITS` | `imperial` | `imperial` or `metric` |
| `DEMO_STATE_DIR` | `state` next to the exe | alerts and Spotify tokens |
| `DEMO_MUSIC_DIR` | _(off)_ | music folders |
| `SPOTIFY_CLIENT_ID` / `SPOTIFY_CLIENT_SECRET` | | from developer.spotify.com |
| `SPOTIFY_REDIRECT` | `http://127.0.0.1:8080/spotify/callback` | must match the app's redirect URI |
| `HA_URL` / `HA_TOKEN` | | Home Assistant URL and a long-lived access token |
| `NTFY_URL` / `NTFY_TOKEN` | | push a phone notification through [ntfy](https://ntfy.sh) when an alert goes off |

**Spotify:** create an app at developer.spotify.com/dashboard with the redirect URI above, put its ID and secret
in `skippy.env`, restart, open http://127.0.0.1:8080/spotify/login once and approve. Playback goes to whichever
Spotify app is active.

**Alerts and music without the page (Windows):** `Skippy agent` is a tray app in your logon session. It rings
timers, alarms and reminders (a chime, Skippy's spoken announcement and a Windows notification, repeating for
about two minutes) and plays the radio or library music Skippy starts, so both carry on with the page closed.
Click the notification, use the tray menu, tap **Stop** on the page or say "stop" to silence an alert. While
the agent runs, the page's player bar is its remote. Without it, an open page rings alerts and plays music.

**Wake word:** with always-on listening, Skippy only answers sentences that contain his name. Say "Skippy" on
its own to get a ping and eight seconds to ask; after each answer you can follow up for eight seconds without
the name. The button at the top turns the wake word off (it stays on while music plays, since the mic hears
the music). Typing and tap-to-record never need it.

## Windows service

```powershell
.\install-service.ps1             # publish, then one UAC prompt: install or redeploy service "Skippy" and start it
.\install-service.ps1 -Uninstall  # stop and delete the service (files stay)
```

The service runs `service\Skippy.exe serve` as LocalSystem, starts automatically and restarts on failure.
Settings are in `service\skippy.env` (created once, never overwritten; `Restart-Service Skippy` after editing).
The script also starts the tray agent as you and adds it to your Startup folder. Logs go to Event Viewer >
Application, source `Skippy`. To use it from other devices, set `DEMO_BIND=0.0.0.0`, open the firewall, and
put it behind HTTPS so browsers allow the microphone.

## More settings

| Variable | Default | Meaning |
|---|---|---|
| `PORT` / `DEMO_BIND` | `8080` / `0.0.0.0` | where the brain listens |
| `VOICE_URL` | `http://127.0.0.1:8775` | voice server |
| `DEMO_PERSONA_FILE` | `SOUL.MD` next to the exe | persona file; `builtin` uses the short fallback in `PersonaText.cs` |
| `DEMO_HIST_TURNS` | `8` | earlier turns sent with each question |
| `DEMO_NUM_PREDICT` / `DEMO_TEMPERATURE` | `160` / `0.8` | Ollama reply length and temperature |
| `DEMO_MAX_TEXT` / `DEMO_MAX_AUDIO` | `600` chars / 2 MB | input limits |
| `DEMO_RATE_MAX` / `DEMO_RATE_WINDOW` | `20` / `60` s | per-IP rate limit |
| `DEMO_MAX_CONCURRENCY` / `DEMO_MAX_SESSIONS` / `DEMO_SESSION_TTL` | `6` / `2000` / `1800` s | load limits |
| `DEMO_CLIENT_IP_HEADER` | _(none)_ | trust this header for the client IP behind a proxy |
| `DEMO_BRIDGES_ENABLED` / `DEMO_ASSETS` | off / `assets` | filler lines from `assets\bridges` (make them with `gen-bridges`) |
| `DEMO_RAG_ENABLED` / `RAG_URL` / `DEMO_RAG_K` | off | use the book index |
| `DEMO_QALOG_FILE` / `DEMO_DEBUG_PASSWORD` | _(off)_ | log conversations and view them at `/debug` |

The RAG commands use `RAG_INDEX_DIR`, `RAG_EMBED_MODEL` (Ollama, default `bge-m3`), `RAG_BIND`, `RAG_PORT`,
`RAG_MAX_K`, `RAG_CHARS`, `RAG_CHUNK_WORDS`, `RAG_CHUNK_OVERLAP` and `RAG_EMBED_BATCH`. Only index books you
own, and keep the index to yourself.

Note: on Windows don't turn on .NET `InvariantGlobalization`; the Windows voice (System.Speech) can't load any
voice with it. The Linux builds use it on purpose.
