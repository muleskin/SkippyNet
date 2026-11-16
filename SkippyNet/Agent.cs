#if WINDOWS
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Text.Json.Nodes;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using WF = System.Windows.Forms;

namespace SkippyNet;

/// <summary>
/// <c>Skippy agent</c>: a tray app in your logon session (started from the Startup folder). The
/// Skippy service can't make sound or show notifications from session 0, so this does it for
/// the service: it rings timers/alarms/reminders (chime, spoken announcement, Windows
/// notification) and plays the music Skippy starts, with or without a Skippy page open.
/// Talks to the brain at SKIPPY_URL (default http://127.0.0.1:PORT).
/// </summary>
internal static class Agent
{
    public static int Run()
    {
        using var mutex = new Mutex(true, @"Local\SkippyNetAgent", out var first);
        if (!first) { Console.Error.WriteLine("Skippy agent is already running."); return 0; }
        var baseUrl = Env.Str("SKIPPY_URL", $"http://127.0.0.1:{Env.Int("PORT", 8080)}").TrimEnd('/');
        var ui = new Thread(() =>
        {
            WF.Application.EnableVisualStyles();
            WF.Application.SetHighDpiMode(WF.HighDpiMode.PerMonitorV2);
            WF.Application.Run(new AgentContext(baseUrl));
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        return 0;
    }
}

internal sealed class AgentContext : WF.ApplicationContext
{
    const int RingEveryMs = 12_000, RingTimes = 10, SpeakTimes = 4;

    readonly string _base;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    readonly WF.NotifyIcon _tray;
    readonly WF.ToolStripMenuItem _miPause, _miStopMusic, _miStopAlarms;
    readonly WF.Timer _tick;
    readonly SynchronizationContext _ui;
    readonly AgentPlayer _player;
    readonly AlertSounds _sounds = new();
    readonly Dictionary<string, Ring> _ringing = [];
    bool _syncing, _online = true;
    long _skew;     // server clock - local clock

    sealed class Ring { public int Count; public long NextAt; public string Label = ""; }

    public AgentContext(string baseUrl)
    {
        _base = baseUrl;
        _ui = SynchronizationContext.Current ?? new WF.WindowsFormsSynchronizationContext();
        _player = new AgentPlayer(baseUrl, a => _ui.Post(_ => a(), null), Balloon);

        var menu = new WF.ContextMenuStrip();
        menu.Items.Add("Open Skippy", null, (_, _) => OpenPage());
        _miPause = new WF.ToolStripMenuItem("Pause music", null, (_, _) => _player.Command(_player.Playing ? "pause" : "resume"));
        _miStopMusic = new WF.ToolStripMenuItem("Stop music", null, (_, _) => _player.Command("stop"));
        _miStopAlarms = new WF.ToolStripMenuItem("Stop alarm", null, (_, _) => DismissRinging());
        menu.Items.Add(_miPause);
        menu.Items.Add(_miStopMusic);
        menu.Items.Add(_miStopAlarms);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("Exit Skippy agent", null, (_, _) => Quit());
        menu.Opening += (_, _) =>
        {
            _miPause.Text = _player.Playing ? "Pause music" : "Resume music";
            _miPause.Enabled = _player.Title != "";
            _miStopMusic.Enabled = _player.Title != "";
            _miStopAlarms.Enabled = _ringing.Count > 0;
        };

        _tray = new WF.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Skippy",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => OpenPage();
        _tray.BalloonTipClicked += (_, _) => { if (_ringing.Count > 0) DismissRinging(); };

        _tick = new WF.Timer { Interval = 1000 };
        _tick.Tick += async (_, _) => await SyncAsync();
        _tick.Start();
    }

    static Icon LoadIcon()
    {
        try
        {
            using var png = Embedded.OpenFile(Path.Combine(AppContext.BaseDirectory, "web", "icon-192.png"), "web/icon-192.png");
            if (png != null)
            {
                using var src = new Bitmap(png);
                using var bmp = new Bitmap(src, new Size(32, 32));
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
        catch { }
        return SystemIcons.Application;
    }

    void OpenPage()
    {
        try { Process.Start(new ProcessStartInfo(_base + "/") { UseShellExecute = true }); } catch { }
    }

    void Balloon(string title, string text)
    {
        _ui.Post(_ => { try { _tray.ShowBalloonTip(10_000, title, text, WF.ToolTipIcon.Info); } catch { } }, null);
    }

    async Task SyncAsync()
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            var body = new JsonObject { ["player"] = _player.Status() };
            using var r = await _http.PostAsync(_base + "/api/agent/sync",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            r.EnsureSuccessStatusCode();
            var d = JsonNode.Parse(await r.Content.ReadAsStringAsync()) as JsonObject;
            if (d is null) return;
            if (!_online) { _online = true; _tray.Text = "Skippy"; }
            _skew = (d["now"]?.GetValue<long>() ?? Now()) - Now();
            if (d["cmds"] is JsonArray cmds)
                foreach (var c in cmds.OfType<JsonObject>()) _player.Handle(c);
            _player.Duck = (d["duck"]?.GetValue<bool>() ?? false) || _ringing.Count > 0;
            if (d["alerts"] is JsonArray alerts) Alerts(alerts.OfType<JsonObject>().ToList());
        }
        catch (Exception)
        {
            if (_online) { _online = false; _tray.Text = "Skippy (service not reachable)"; }
        }
        finally { _syncing = false; }
    }

    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    void Alerts(List<JsonObject> alerts)
    {
        var now = Now() + _skew;
        var pending = alerts.ToDictionary(a => a["id"]!.GetValue<string>());
        // dismissed elsewhere (the page, voice "stop", the phone): stop ringing
        foreach (var id in _ringing.Keys.Where(id => !pending.ContainsKey(id)).ToList())
        {
            _ringing.Remove(id);
            if (_ringing.Count == 0) _sounds.StopAll();
        }
        foreach (var (id, a) in pending)
        {
            var due = a["due"]?.GetValue<long>() ?? long.MaxValue;
            if (due > now) continue;
            if (!_ringing.TryGetValue(id, out var ring))
            {
                ring = new Ring { Label = a["label"]?.GetValue<string>() ?? "" };
                _ringing[id] = ring;
                var kind = a["kind"]?.GetValue<string>() ?? "timer";
                var title = kind switch { "alarm" => "⏰ Alarm", "reminder" => "📝 Reminder", _ => "⏲ Timer done" };
                Balloon(title, $"{ring.Label}\nClick here, say \"stop\", or use the tray menu to silence it.");
            }
            if (Now() < ring.NextAt) continue;
            if (ring.Count >= RingTimes) { _ = DoneAsync(id); _ringing.Remove(id); continue; }
            _sounds.Chime();
            if (ring.Count < SpeakTimes) _ = SpeakAsync(id);
            ring.Count++;
            ring.NextAt = Now() + RingEveryMs;
        }
        _player.Duck = _player.Duck || _ringing.Count > 0;
    }

    async Task SpeakAsync(string id)
    {
        try
        {
            using var r = await _http.PostAsync($"{_base}/api/agent/alerts/{Uri.EscapeDataString(id)}/speak", null);
            if (!r.IsSuccessStatusCode) return;
            var pcm = await r.Content.ReadAsByteArrayAsync();
            if (pcm.Length > 100 && _ringing.ContainsKey(id)) _sounds.Pcm(pcm, 24000);
        }
        catch { }
    }

    async Task DoneAsync(string id)
    {
        try { using var _ = await _http.PostAsync($"{_base}/api/agent/alerts/{Uri.EscapeDataString(id)}/done", null); } catch { }
    }

    void DismissRinging()
    {
        foreach (var id in _ringing.Keys.ToList()) _ = DoneAsync(id);
        _ringing.Clear();
        _sounds.StopAll();
    }

    void Quit()
    {
        _tick.Stop();
        _player.Command("stop");
        _sounds.StopAll();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }
}

/// <summary>Chime + spoken announcements, one after another on a worker thread.</summary>
internal sealed class AlertSounds
{
    readonly BlockingCollection<byte[]> _q = new();
    readonly System.Media.SoundPlayer _sp = new();
    static readonly byte[] ChimeWav = MakeChime();

    public AlertSounds()
    {
        var t = new Thread(() =>
        {
            foreach (var wav in _q.GetConsumingEnumerable())
            {
                try { _sp.Stream = new MemoryStream(wav); _sp.PlaySync(); } catch { }
            }
        }) { IsBackground = true, Name = "skippy-alert-audio" };
        t.Start();
    }

    public void Chime() => _q.Add(ChimeWav);
    public void Pcm(byte[] pcm16, int rate) => _q.Add(Wav(pcm16, rate));

    public void StopAll()
    {
        while (_q.TryTake(out _)) { }
        try { _sp.Stop(); } catch { }
    }

    static byte[] MakeChime()
    {
        // the page's chime: three rising sine notes with a quick decay
        const int rate = 24000;
        var len = (int)(rate * 1.2);
        var pcm = new byte[len * 2];
        double[] f = [880, 1175, 1568];
        for (int i = 0; i < len; i++)
        {
            double t = (double)i / rate, v = 0;
            for (int n = 0; n < 3; n++)
            {
                var s = t - n * 0.22;
                if (s < 0 || s > 0.55) continue;
                var env = s < 0.02 ? s / 0.02 : Math.Exp(-(s - 0.02) * 9);
                v += Math.Sin(2 * Math.PI * f[n] * s) * env * 0.3;
            }
            var x = (short)Math.Clamp(v * 32767, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)x; pcm[i * 2 + 1] = (byte)(x >> 8);
        }
        return Wav(pcm, rate);
    }

    static byte[] Wav(byte[] pcm, int rate)
    {
        var ms = new MemoryStream(44 + pcm.Length);
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        }
        return ms.ToArray();
    }
}

/// <summary>
/// Plays radio streams and library tracks with the Windows media player engine (MP3/AAC/OGG/FLAC,
/// Icecast streams), shows up in Windows' media controls, and keeps playing with no page open.
/// </summary>
internal sealed class AgentPlayer
{
    readonly string _base;
    readonly Action<Action> _post;
    readonly Action<string, string> _balloon;
    readonly MediaPlayer _mp;
    List<(string Url, string Title)> _queue = [];
    int _i;
    string _source = "";
    double _vol = 0.8;
    bool _duck;

    public AgentPlayer(string baseUrl, Action<Action> postToUi, Action<string, string> balloon)
    {
        _base = baseUrl; _post = postToUi; _balloon = balloon;
        _mp = new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Media, Volume = _vol };
        _mp.CommandManager.IsEnabled = true;
        _mp.CommandManager.NextBehavior.EnablingRule = MediaCommandEnablingRule.Always;
        _mp.CommandManager.NextReceived += (_, _) => _post(() => Next());
        _mp.MediaEnded += (_, _) => _post(() => { if (_source == "library") Next(); else Stop(); });
        _mp.MediaFailed += (_, e) => _post(() =>
        {
            if (_source == "library" && _i + 1 < _queue.Count) { Next(); return; }
            var t = Title;
            Stop();
            _balloon("Skippy", $"Couldn't play {t}.");
        });
    }

    public string Title => _i < _queue.Count ? _queue[_i].Title : "";
    public bool Playing => _queue.Count > 0 && _mp.PlaybackSession.PlaybackState is MediaPlaybackState.Playing
                                                   or MediaPlaybackState.Opening or MediaPlaybackState.Buffering;

    public bool Duck
    {
        get => _duck;
        set { if (_duck == value) return; _duck = value; ApplyVolume(); }
    }

    void ApplyVolume() => _mp.Volume = _duck ? _vol * 0.15 : _vol;

    public JsonObject Status() => new()
    {
        ["playing"] = Playing,
        ["title"] = Title,
        ["source"] = _source,
        ["hasNext"] = _source == "library" && _i + 1 < _queue.Count,
        ["volume"] = Math.Round(_vol, 2),
    };

    public void Handle(JsonObject c)
    {
        switch (c["do"]?.GetValue<string>())
        {
            case "play" when c["queue"] is JsonArray q:
                _queue = q.OfType<JsonObject>()
                    .Select(t => (Url: t["url"]?.GetValue<string>() ?? "", Title: t["title"]?.GetValue<string>() ?? ""))
                    .Where(t => t.Url != "").ToList();
                _source = c["source"]?.GetValue<string>() == "library" ? "library" : "radio";
                _i = 0;
                Start();
                break;
            case "media":
                Command(c["cmd"]?.GetValue<string>() ?? "");
                break;
        }
    }

    public void Command(string cmd)
    {
        switch (cmd)
        {
            case "pause": _mp.Pause(); break;
            case "resume": if (_queue.Count > 0) _mp.Play(); break;
            case "stop": Stop(); break;
            case "next": if (_source == "library") Next(); break;
            case "louder": _vol = Math.Min(1, _vol + 0.2); ApplyVolume(); break;
            case "quieter": _vol = Math.Max(0.05, _vol - 0.2); ApplyVolume(); break;
        }
    }

    void Start()
    {
        if (_i >= _queue.Count) { Stop(); return; }
        var (url, title) = _queue[_i];
        if (url.StartsWith('/')) url = _base + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https")) { Next(); return; }
        var item = new MediaPlaybackItem(MediaSource.CreateFromUri(uri));
        var props = item.GetDisplayProperties();
        props.Type = MediaPlaybackType.Music;
        props.MusicProperties.Title = title;
        props.MusicProperties.Artist = "Skippy";
        item.ApplyDisplayProperties(props);
        _mp.Source = item;
        ApplyVolume();
        _mp.Play();
    }

    void Next() { _i++; Start(); }

    void Stop()
    {
        _mp.Pause();
        _mp.Source = null;
        _queue = []; _i = 0; _source = "";
    }
}
#endif
