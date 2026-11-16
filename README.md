# SkippyNet

A voice companion in a shiny beer can: talk to Skippy in your browser and he answers out loud, with attitude.
He can also run timers and alarms, check the weather, look things up, play radio and music, and control a
Home Assistant smart home. One .NET 10 program for Windows or Linux, plus an optional Python GPU voice server.

![Skippy](SkippyNet/web/icon-512.png)

On Linux or macOS, `./install.sh` installs .NET, builds Skippy into `~/skippy` and can set up a systemd
service. On Windows, see `SkippyNet/install-service.ps1`.

Everything is in [`SkippyNet/`](SkippyNet/); start with its [README](SkippyNet/README.md). The persona is
[`SOUL.MD`](SOUL.MD), and editing it changes how Skippy behaves.

> **Fan project.** Skippy is a character created by Craig Alanson for the *Expeditionary Force* novels and
> voiced in the audiobooks by R.C. Bray. SkippyNet is unofficial, non-commercial and for personal use; nobody
> involved with the books made or endorses it. No book text, audio or artwork is included. If you enjoy
> Skippy, buy the books: [craigalanson.com](https://www.craigalanson.com/).
>
> The optional voice server uses the XTTS v2 model under the Coqui Public Model License (non-commercial). Only
> clone a voice you have the right to use.

Inspired by [flyersa/skippy-demo](https://github.com/flyersa/skippy-demo).
