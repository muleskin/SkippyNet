using System.Text;
using System.Text.Json.Nodes;

namespace SkippyNet;

/// <summary>
/// Server side of the desktop agent (<c>Skippy agent</c>, see Agent.cs). The service runs in
/// session 0 and can't play sound or show notifications, so a small tray app in your logon
/// session does that. It syncs with the brain about once a second: it reports what it's playing,
/// gets queued player commands, the pending alerts (all devices) and whether to duck the music.
/// While the agent is online, music plays there (and keeps playing when the page is closed) and
/// the agent rings timers; the page becomes a remote control.
/// </summary>
internal static class AgentHub
{
    static readonly object _lock = new();
    static readonly List<JsonObject> _cmds = [];
    static JsonObject _player = new() { ["playing"] = false, ["title"] = "", ["source"] = "" };
    static long _lastSeen, _duckUntil;

    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>The agent synced in the last few seconds.</summary>
    public static bool Online => Now() - Interlocked.Read(ref _lastSeen) < 6000;

    public static void Send(JsonObject cmd)
    {
        lock (_lock) { _cmds.Add(cmd); if (_cmds.Count > 50) _cmds.RemoveAt(0); }
    }

    /// <summary>The page is thinking/speaking: turn the music down (auto-expires as a safety net).</summary>
    public static void Duck(bool on) => Interlocked.Exchange(ref _duckUntil, on ? Now() + 120_000 : 0);

    public static JsonObject Player()
    {
        lock (_lock)
        {
            var p = (JsonObject)_player.DeepClone();
            p["agent"] = Online;
            if (!Online) p["playing"] = false;
            return p;
        }
    }

    /// <summary>One line for the LLM context.</summary>
    public static string NowPlaying()
    {
        if (!Online) return "";
        lock (_lock)
        {
            var t = _player["title"]?.GetValue<string>() ?? "";
            var on = _player["playing"]?.GetValue<bool>() ?? false;
            return t == "" ? "Nothing is playing on the PC speakers. " : $"On the PC speakers: {t} ({(on ? "playing" : "paused")}). ";
        }
    }

    public static JsonObject Sync(JsonObject? status)
    {
        Interlocked.Exchange(ref _lastSeen, Now());
        JsonArray cmds;
        lock (_lock)
        {
            if (status?["player"] is JsonObject p) _player = (JsonObject)p.DeepClone();
            cmds = new JsonArray(_cmds.Select(c => (JsonNode)c.DeepClone()).ToArray());
            _cmds.Clear();
        }
        return new JsonObject
        {
            ["now"] = Now(),
            ["cmds"] = cmds,
            ["duck"] = Now() < Interlocked.Read(ref _duckUntil),
            ["alerts"] = new JsonArray(Abilities.Alerts.ListAll().Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id, ["kind"] = a.Kind, ["label"] = a.Label, ["due"] = a.Due,
            }).ToArray()),
        };
    }

    /// <summary>
    /// While the agent is online, hand music to it: "play" goes to the agent only, "media" to both
    /// (the page may be showing Spotify). The page gets {"do":"player"} to refresh its bar.
    /// </summary>
    public static JsonArray Route(JsonArray client)
    {
        if (!Online) return client;
        var outp = new JsonArray();
        var touched = false;
        foreach (var n in client)
        {
            if (n is not JsonObject a) continue;
            var kind = a["do"]?.GetValue<string>();
            if (kind == "play") { Send((JsonObject)a.DeepClone()); touched = true; continue; }
            if (kind == "media") { Send((JsonObject)a.DeepClone()); touched = true; }
            if (kind == "spotify") Send(new JsonObject { ["do"] = "media", ["cmd"] = "stop" });   // one thing at a time
            outp.Add(a.DeepClone());
        }
        if (touched) outp.Add(new JsonObject { ["do"] = "player" });
        return outp;
    }
}

/// <summary>
/// Optional phone push when an alert goes off, so you hear about it away from the PC too.
/// NTFY_URL = a topic URL on ntfy.sh or your own ntfy server (install the ntfy app and subscribe).
/// Runs in the service, so it works with no page and no agent.
/// </summary>
internal static class AlertPush
{
    static readonly string Url = Env.Str("NTFY_URL", "").Trim();
    static readonly string Token = Env.Str("NTFY_TOKEN", "").Trim();
    static readonly HashSet<string> _sent = [];

    public static void Start(HttpClient http, ILogger log)
    {
        if (Url == "") return;
        if (!Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            log.LogWarning("NTFY_URL must be an http(s) URL; phone push is off");
            return;
        }
        // Don't re-send alerts that were already overdue when the service started.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var a in Abilities.Alerts.ListAll()) if (a.Due <= now) _sent.Add(a.Id);
        log.LogInformation("phone push on: {Url}", new Uri(Url).Host);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(5000);
                try
                {
                    var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    foreach (var a in Abilities.Alerts.ListAll().Where(a => a.Due <= t && !_sent.Contains(a.Id)))
                    {
                        _sent.Add(a.Id);
                        using var req = new HttpRequestMessage(HttpMethod.Post, Url)
                        {
                            Content = new StringContent(a.Say, Encoding.UTF8, "text/plain"),
                        };
                        req.Headers.Add("Title", a.Kind switch { "alarm" => "Alarm", "reminder" => "Reminder", _ => "Timer done" } + ": " + a.Label);
                        req.Headers.Add("Priority", a.Kind == "reminder" ? "default" : "high");
                        req.Headers.Add("Tags", a.Kind == "alarm" ? "alarm_clock" : a.Kind == "reminder" ? "memo" : "timer_clock");
                        if (Token != "") req.Headers.Authorization = new("Bearer", Token);
                        using var r = await http.SendAsync(req);
                        if (!r.IsSuccessStatusCode) log.LogWarning("ntfy push failed: {Code}", (int)r.StatusCode);
                    }
                }
                catch (Exception e) { log.LogWarning("ntfy push failed: {Err}", e.Message); }
            }
        });
    }
}
