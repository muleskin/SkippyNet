using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SkippyNet;

/// <summary>
/// Alexa-style abilities. The LLM ends a reply with hidden action lines (<c>&lt;&lt;do {json}&gt;&gt;</c>);
/// the brain strips them from the spoken text and runs them. Server-side: timers/alarms/reminders
/// (persisted), weather (Open-Meteo), internet radio (radio-browser.info), a local music library,
/// Spotify (Web API on your active device) and Home Assistant. Client-side actions (play a stream,
/// pause, show an "open Amazon Music" button) go back to the page in X-Skippy-Actions.
/// </summary>
internal static class Abilities
{
    static readonly string StateDir = Env.Str("DEMO_STATE_DIR", Path.Combine(AppContext.BaseDirectory, "state"));
    static readonly string HomePlace = Env.Str("DEMO_HOME_PLACE", "").Trim();
    static readonly bool Metric = Env.Str("DEMO_UNITS", "imperial").Trim().Equals("metric", StringComparison.OrdinalIgnoreCase);
    public static readonly bool WebSearch = Env.Flag("CLAUDE_WEB", "1");

    static readonly Regex ActionRe = new(@"<<\s*do\s+(\{.*?\})\s*>>", RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    static HttpClient _http = null!;
    static ILogger _log = null!;
    public static AlertStore Alerts { get; private set; } = null!;
    public static MusicLibrary Music { get; private set; } = null!;
    public static Spotify Spotify { get; private set; } = null!;
    public static HomeAssistant Home { get; private set; } = null!;

    public static void Init(HttpClient http, ILogger log)
    {
        _http = http; _log = log;
        Directory.CreateDirectory(StateDir);
        Alerts = new AlertStore(Path.Combine(StateDir, "alerts.json"));
        Music = new MusicLibrary(Env.Str("DEMO_MUSIC_DIR", ""), log);
        Spotify = new Spotify(http, Path.Combine(StateDir, "spotify.json"), log);
        Home = new HomeAssistant(http, log);
        _log.LogInformation("abilities: state={State} home={Home} music={Music} spotify={Spotify} homeassistant={HA} web={Web}",
            StateDir, HomePlace == "" ? "(not set)" : HomePlace, Music.Describe(), Spotify.Describe(), Home.Describe(), WebSearch);
    }

    // --- prompt ---------------------------------------------------------------------------------

    /// <summary>Static instructions appended to the persona (same text every turn).</summary>
    public static string Instructions(bool claude) => $$$"""

        ## Abilities — you live on a home device and can actually do things

        To do something, end your reply with one action line per action, exactly like this:
        <<do {"do":"timer","seconds":600,"label":"pasta"}>>
        Action lines must be valid JSON, come after everything you say, and are hidden from the human and carried
        out for real. Never read them out, mention them, or describe the JSON. Only act when the human asks.
        Keep the spoken part short, in character, and talk as if it's already done.

        - Timer: {"do":"timer","seconds":600,"label":"pasta"}
        - Alarm: {"do":"alarm","at":"2026-01-31T07:30","label":"wake up"}  (local time; a bare time means the next one coming)
        - Reminder: {"do":"reminder","at":"2026-01-31T15:00","text":"call Bob"}
        - Cancel: {"do":"cancel","label":"pasta"} or {"do":"cancel","id":"a3"} or {"do":"cancel","all":true}
        - Weather: {"do":"weather","when":"now|today|tomorrow|week","place":"Chicago"}  (leave out place for home).
          You will be handed the forecast and asked again, so don't guess; just say you're checking.
        - Internet radio: {"do":"radio","query":"classic rock"}  (a genre or a station name)
        - Music library: {"do":"music","query":"Boston"}  (only if the context says the library is available)
        - Spotify: {"do":"spotify","query":"Hotel California","type":"track|artist|album|playlist"}  (only if connected)
        - Music control: {"do":"media","cmd":"pause|resume|stop|next|louder|quieter"}
        - Open a service: {"do":"open","service":"amazon_music|siriusxm|spotify|youtube_music","query":"jazz"}
          shows a button the human taps. Amazon Music and SiriusXM can't be controlled directly, so use this for them.
        - Smart home: {"do":"home","service":"light.turn_on","entity":"light.kitchen","data":{"brightness_pct":50}}
          (only entities listed in the context; states are listed there too)
        {{{(claude && WebSearch ?"\nFor news, sports scores, prices and facts you aren't sure of, use your web search tool, then answer in character.\n" : "")}}}
        Never sing, quote or recite song lyrics, even when music is playing — describe the song instead.
        """;

    /// <summary>Per-turn context (time, alerts, what's connected). Goes with the user's message.</summary>
    public static string Context(string deviceId)
    {
        var now = DateTime.Now;
        var sb = new StringBuilder("[Device context, not said by the human] ");
        sb.Append($"Now: {now:dddd, MMMM d yyyy, h:mm tt} ({TimeZoneInfo.Local.StandardName}). ");
        sb.Append(HomePlace == "" ? "Home location: not set (ask where if they want home weather). " : $"Home: {HomePlace}. ");
        var alerts = Alerts.List(deviceId);
        if (alerts.Count == 0) sb.Append("Active alerts: none. ");
        else
        {
            sb.Append("Active alerts: ");
            sb.Append(string.Join("; ", alerts.Select(a =>
            {
                var left = DateTimeOffset.FromUnixTimeMilliseconds(a.Due) - DateTimeOffset.UtcNow;
                var when = DateTimeOffset.FromUnixTimeMilliseconds(a.Due).ToLocalTime();
                return $"{a.Id} {a.Kind} \"{a.Label}\" at {when:h:mm tt} ({Fmt(left)} left)";
            })));
            sb.Append(". ");
        }
        sb.Append(AgentHub.NowPlaying());
        sb.Append($"Music library: {(Music.Available ? "available" : "not set up")}. ");
        sb.Append($"Spotify: {(Spotify.Connected ? "connected" : "not connected")}. ");
        var ents = Home.EntitySummary();
        sb.Append(ents == "" ? "Smart home: not set up." : "Smart home entities: " + ents);
        return sb.ToString();
    }

    static string Fmt(TimeSpan t)
    {
        if (t < TimeSpan.Zero) return "0s";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h{t.Minutes:00}m";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes}m{t.Seconds:00}s";
        return $"{t.Seconds}s";
    }

    // --- parse + run ---------------------------------------------------------------------------

    public static (string Spoken, List<JsonObject> Actions) Parse(string reply)
    {
        var actions = new List<JsonObject>();
        foreach (Match m in ActionRe.Matches(reply))
        {
            try { if (JsonNode.Parse(m.Groups[1].Value) is JsonObject o && o["do"] is not null) actions.Add(o); }
            catch (JsonException) { }
        }
        var spoken = ActionRe.Replace(reply, "");
        // A model that half-formats an action ("<<do" with no closing) shouldn't get it read aloud.
        var cut = spoken.IndexOf("<<", StringComparison.Ordinal);
        if (cut >= 0) spoken = spoken[..cut];
        return (Regex.Replace(spoken, @"[ \t]+\n", "\n").Trim(), actions);
    }

    public sealed record RunResult(JsonArray Client, string? Info);

    /// <summary>Runs the actions. Client gets the page-side actions; Info (weather) asks for a second LLM pass.</summary>
    public static async Task<RunResult> RunAsync(string deviceId, List<JsonObject> actions, CancellationToken ct)
    {
        var client = new JsonArray();
        var info = new List<string>();
        foreach (var a in actions.Take(6))
        {
            var kind = Str(a, "do").ToLowerInvariant();
            try
            {
                switch (kind)
                {
                    case "timer":
                    {
                        var secs = Math.Clamp(Int(a, "seconds"), 1, 7 * 24 * 3600);
                        var label = Str(a, "label", "timer");
                        Alerts.Add(deviceId, "timer", label, $"Hey, monkey. Your {label} timer is done.",
                            DateTimeOffset.UtcNow.AddSeconds(secs));
                        client.Add(new JsonObject { ["do"] = "alerts" });
                        break;
                    }
                    case "alarm":
                    case "reminder":
                    {
                        var at = ParseLocal(Str(a, "at"));
                        if (at is null) { info.Add($"(couldn't understand the time for that {kind})"); break; }
                        var label = kind == "alarm" ? Str(a, "label", "alarm") : Str(a, "text", Str(a, "label", "reminder"));
                        var say = kind == "alarm" ? $"Rise and shine, monkey. Your {label} alarm is going off."
                                                  : $"Reminder, monkey: {label}.";
                        Alerts.Add(deviceId, kind, label, say, at.Value);
                        client.Add(new JsonObject { ["do"] = "alerts" });
                        break;
                    }
                    case "cancel":
                        Alerts.Cancel(deviceId, Str(a, "id"), Str(a, "label"), a["all"]?.GetValueKind() == JsonValueKind.True);
                        client.Add(new JsonObject { ["do"] = "alerts" });
                        break;
                    case "weather":
                        info.Add(await WeatherAsync(Str(a, "place", HomePlace), Str(a, "when", "today"), ct));
                        break;
                    case "radio":
                    {
                        var st = await RadioAsync(Str(a, "query"), ct);
                        if (st is null) info.Add($"(no working radio station found for \"{Str(a, "query")}\")");
                        else client.Add(st);
                        break;
                    }
                    case "music":
                    {
                        var tracks = Music.Search(Str(a, "query"));
                        if (tracks.Count == 0) info.Add($"(nothing in the music library matches \"{Str(a, "query")}\")");
                        else client.Add(new JsonObject
                        {
                            ["do"] = "play", ["source"] = "library", ["title"] = tracks[0].Title,
                            ["queue"] = new JsonArray(tracks.Select(t => (JsonNode)new JsonObject { ["url"] = $"/music/{t.Id}", ["title"] = t.Title }).ToArray()),
                        });
                        break;
                    }
                    case "spotify":
                    {
                        var (ok, msg) = await Spotify.PlayAsync(Str(a, "query"), Str(a, "type", "track"), ct);
                        if (ok) client.Add(new JsonObject { ["do"] = "spotify", ["title"] = msg });
                        else info.Add($"(Spotify: {msg})");
                        break;
                    }
                    case "media":
                    {
                        var cmd = Str(a, "cmd").ToLowerInvariant();
                        if (Spotify.Connected && Spotify.Active) await Spotify.ControlAsync(cmd, ct);
                        client.Add(new JsonObject { ["do"] = "media", ["cmd"] = cmd });
                        break;
                    }
                    case "open":
                    {
                        var (label, url) = OpenUrl(Str(a, "service"), Str(a, "query"));
                        if (url != "") client.Add(new JsonObject { ["do"] = "open", ["label"] = label, ["url"] = url });
                        break;
                    }
                    case "home":
                    {
                        var res = await Home.CallAsync(Str(a, "service"), Str(a, "entity"), a["data"] as JsonObject, ct);
                        if (res != null) info.Add($"(smart home: {res})");
                        break;
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogWarning("action {Kind} failed: {Err}", kind, e.Message);
                info.Add($"({kind} failed: {e.Message})");
            }
        }
        // Only weather (and failures) need Skippy to speak again with the result.
        return new RunResult(client, info.Count == 0 ? null : string.Join("\n", info));
    }

    static string Str(JsonObject o, string k, string def = "") =>
        o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() != "" ? s.Trim() : def;

    static int Int(JsonObject o, string k)
    {
        if (o[k] is not JsonValue v) return 0;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return v.TryGetValue<string>(out var s) && int.TryParse(s, out i) ? i : 0;
    }

    static DateTimeOffset? ParseLocal(string s)
    {
        if (s == "") return null;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
        {
            // "07:30" with no date: today if still ahead, else tomorrow.
            if (!s.Contains('-') && !s.Contains('/') && dt < DateTime.Now) dt = dt.AddDays(1);
            return new DateTimeOffset(dt);
        }
        return null;
    }

    static (string Label, string Url) OpenUrl(string service, string q)
    {
        var e = Uri.EscapeDataString(q);
        return service.ToLowerInvariant() switch
        {
            "amazon_music" or "amazon" or "prime_music" => ("Open Amazon Music", q == "" ? "https://music.amazon.com/" : $"https://music.amazon.com/search/{e}"),
            "siriusxm" or "sirius" => ("Open SiriusXM", q == "" ? "https://www.siriusxm.com/player" : $"https://www.siriusxm.com/player/search?q={e}"),
            "spotify" => ("Open Spotify", q == "" ? "https://open.spotify.com/" : $"https://open.spotify.com/search/{e}"),
            "youtube_music" or "youtube" => ("Open YouTube Music", q == "" ? "https://music.youtube.com/" : $"https://music.youtube.com/search?q={e}"),
            _ => ("", ""),
        };
    }

    // --- weather (Open-Meteo, no key) ----------------------------------------------------------

    static readonly ConcurrentDictionary<string, (double Lat, double Lon, string Name)> GeoCache = new(StringComparer.OrdinalIgnoreCase);

    static async Task<string> WeatherAsync(string place, string when, CancellationToken ct)
    {
        if (place == "") return "(no home location is set and no place was given; ask the human where they are)";
        if (!GeoCache.TryGetValue(place, out var geo))
        {
            var name = place.Split(',')[0].Trim();
            var g = await _http.GetFromJsonAsync<JsonNode>(
                $"https://geocoding-api.open-meteo.com/v1/search?count=5&language=en&name={Uri.EscapeDataString(name)}", ct);
            var results = g?["results"] as JsonArray;
            if (results is null || results.Count == 0) return $"(couldn't find a place called \"{place}\")";
            // Prefer a result whose region/country matches the rest of what they said ("Paris, Texas").
            var rest = place.Contains(',') ? place[(place.IndexOf(',') + 1)..].Trim() : "";
            var pick = results.FirstOrDefault(r => rest != "" &&
                ($"{r?["admin1"]} {r?["country"]} {r?["country_code"]}").Contains(rest, StringComparison.OrdinalIgnoreCase)) ?? results[0];
            geo = (pick!["latitude"]!.GetValue<double>(), pick["longitude"]!.GetValue<double>(),
                   $"{pick["name"]}, {pick["admin1"] ?? pick["country"]}");
            GeoCache[place] = geo;
        }
        var u = Metric ? "" : "&temperature_unit=fahrenheit&wind_speed_unit=mph&precipitation_unit=inch";
        var f = await _http.GetFromJsonAsync<JsonNode>(
            "https://api.open-meteo.com/v1/forecast?latitude=" + geo.Lat.ToString(CultureInfo.InvariantCulture) +
            "&longitude=" + geo.Lon.ToString(CultureInfo.InvariantCulture) +
            "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m,relative_humidity_2m" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max" +
            "&timezone=auto&forecast_days=7" + u, ct);
        var deg = Metric ? "°C" : "°F";
        var wind = Metric ? "km/h" : "mph";
        var cur = f!["current"]!;
        var sb = new StringBuilder($"Weather for {geo.Name}: now {cur["temperature_2m"]}{deg} (feels {cur["apparent_temperature"]}{deg}), " +
                                   $"{Wmo(cur["weather_code"]!.GetValue<int>())}, wind {cur["wind_speed_10m"]} {wind}, humidity {cur["relative_humidity_2m"]}%.");
        var d = f["daily"]!;
        int days = when.ToLowerInvariant() switch { "week" => 7, "tomorrow" => 2, _ => 1 };
        for (int i = when.Equals("tomorrow", StringComparison.OrdinalIgnoreCase) ? 1 : 0; i < days; i++)
        {
            var date = DateTime.Parse(d["time"]![i]!.GetValue<string>(), CultureInfo.InvariantCulture);
            sb.Append($" {(i == 0 ? "Today" : i == 1 ? "Tomorrow" : date.ToString("dddd"))}: {Wmo(d["weather_code"]![i]!.GetValue<int>())}, " +
                      $"high {d["temperature_2m_max"]![i]}{deg}, low {d["temperature_2m_min"]![i]}{deg}, " +
                      $"{d["precipitation_probability_max"]![i]}% chance of rain.");
        }
        return sb.ToString();
    }

    static string Wmo(int c) => c switch
    {
        0 => "clear", 1 => "mostly clear", 2 => "partly cloudy", 3 => "overcast", 45 or 48 => "foggy",
        51 or 53 or 55 => "drizzle", 56 or 57 => "freezing drizzle", 61 => "light rain", 63 => "rain", 65 => "heavy rain",
        66 or 67 => "freezing rain", 71 => "light snow", 73 => "snow", 75 => "heavy snow", 77 => "snow grains",
        80 or 81 => "rain showers", 82 => "violent rain showers", 85 or 86 => "snow showers",
        95 => "thunderstorms", 96 or 99 => "thunderstorms with hail", _ => "unsettled",
    };

    // --- internet radio (radio-browser.info, no key) --------------------------------------------

    static async Task<JsonObject?> RadioAsync(string q, CancellationToken ct)
    {
        if (q == "") q = "hits";
        const string api = "https://de1.api.radio-browser.info/json/stations";
        var tries = new[]
        {
            $"{api}/search?name={Uri.EscapeDataString(q)}&hidebroken=true&order=clickcount&reverse=true&limit=12",
            $"{api}/search?tag={Uri.EscapeDataString(q.ToLowerInvariant())}&hidebroken=true&order=clickcount&reverse=true&limit=12",
            $"{api}/search?tagList={Uri.EscapeDataString(string.Join(",", q.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)))}&hidebroken=true&order=clickcount&reverse=true&limit=12",
        };
        foreach (var url in tries)
        {
            var list = await _http.GetFromJsonAsync<JsonArray>(url, ct);
            var pick = list?.OfType<JsonObject>().FirstOrDefault(s =>
            {
                var codec = (s["codec"]?.GetValue<string>() ?? "").ToUpperInvariant();
                var u = s["url_resolved"]?.GetValue<string>() ?? "";
                return (codec is "MP3" or "AAC" or "AAC+" or "OGG") && u.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                       && !u.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            });
            if (pick is not null)
                return new JsonObject
                {
                    ["do"] = "play", ["source"] = "radio",
                    ["title"] = (pick["name"]?.GetValue<string>() ?? q).Trim(),
                    ["queue"] = new JsonArray(new JsonObject { ["url"] = pick["url_resolved"]!.GetValue<string>(), ["title"] = (pick["name"]?.GetValue<string>() ?? q).Trim() }),
                };
        }
        return null;
    }
}

// --- timers / alarms / reminders ---------------------------------------------------------------

internal sealed record Alert(string Id, string Dev, string Kind, string Label, string Say, long Due, bool Done);

internal sealed class AlertStore(string file)
{
    readonly object _lock = new();
    List<Alert> _items = Load(file);
    int _next = 1;

    static List<Alert> Load(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<List<Alert>>(File.ReadAllText(file)) ?? [] : []; }
        catch { return []; }
    }

    void Save()
    {
        // Keep finished ones for a day so a page that was closed can still see what it missed.
        var cutoff = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        _items = _items.Where(a => !a.Done || a.Due > cutoff).ToList();
        try { File.WriteAllText(file, JsonSerializer.Serialize(_items)); } catch { }
    }

    public Alert Add(string dev, string kind, string label, string say, DateTimeOffset due)
    {
        lock (_lock)
        {
            string id;
            do id = "a" + _next++; while (_items.Any(a => a.Id == id));
            var a = new Alert(id, dev, kind, label, say, due.ToUnixTimeMilliseconds(), false);
            _items.Add(a);
            Save();
            return a;
        }
    }

    // One household: every page and the desktop agent share the same alerts. Dev is kept as a
    // record of who set it.
    /// <summary>Pending (not dismissed) alerts, soonest first.</summary>
    public List<Alert> List(string dev) => ListAll();

    public Alert? Get(string dev, string id)
    {
        lock (_lock) return _items.FirstOrDefault(a => a.Id == id);
    }

    /// <summary>Pending alerts of every device (the desktop agent rings them all).</summary>
    public List<Alert> ListAll()
    {
        lock (_lock) return _items.Where(a => !a.Done).OrderBy(a => a.Due).ToList();
    }

    public Alert? GetAny(string id)
    {
        lock (_lock) return _items.FirstOrDefault(a => a.Id == id);
    }

    public void Done(string id)
    {
        lock (_lock)
        {
            var i = _items.FindIndex(a => a.Id == id);
            if (i >= 0 && !_items[i].Done) { _items[i] = _items[i] with { Done = true }; Save(); }
        }
    }

    public void Cancel(string dev, string id, string label, bool all)
    {
        lock (_lock)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                var a = _items[i];
                if (a.Done) continue;
                if (all || (id != "" && a.Id == id) || (label != "" && a.Label.Contains(label, StringComparison.OrdinalIgnoreCase)))
                    _items[i] = a with { Done = true };
            }
            Save();
        }
    }
}

// --- local music library ----------------------------------------------------------------------

internal sealed record Track(int Id, string Path, string Title, string Key);

internal sealed class MusicLibrary
{
    static readonly string[] Exts = [".mp3", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wav"];
    readonly string[] _roots;
    readonly ILogger _log;
    List<Track>? _tracks;
    DateTime _scanned;

    public MusicLibrary(string dirs, ILogger log)
    {
        _log = log;
        _roots = dirs.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(Directory.Exists).ToArray();
    }

    public bool Available => _roots.Length > 0 && Tracks().Count > 0;
    public string Describe() => _roots.Length == 0 ? "off" : string.Join(";", _roots);

    List<Track> Tracks()
    {
        if (_tracks is not null && DateTime.UtcNow - _scanned < TimeSpan.FromMinutes(30)) return _tracks;
        var list = new List<Track>();
        foreach (var root in _roots)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (!Exts.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant())) continue;
                    var rel = System.IO.Path.GetRelativePath(root, f);
                    var title = System.IO.Path.GetFileNameWithoutExtension(f);
                    title = Regex.Replace(title, @"^\d{1,3}[\s._-]+", "");   // drop track numbers
                    list.Add(new Track(list.Count, f, title, rel.ToLowerInvariant()));
                }
            }
            catch (Exception e) { _log.LogWarning("music scan of {Root} failed: {Err}", root, e.Message); }
        }
        _scanned = DateTime.UtcNow;
        _log.LogInformation("music library: {Count} tracks", list.Count);
        return _tracks = list;
    }

    /// <summary>Tracks whose folder/file names contain every word of the query (artist, album, song).</summary>
    public List<Track> Search(string q)
    {
        var words = q.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                     .Where(w => w is not ("by" or "the" or "some" or "songs" or "music" or "play")).ToArray();
        var all = Tracks();
        if (words.Length == 0) return all.OrderBy(_ => Random.Shared.Next()).Take(50).ToList();
        var hits = all.Where(t => words.All(w => t.Key.Contains(w))).ToList();
        // Exact song title match plays first; otherwise album/folder order.
        return hits.OrderByDescending(t => t.Title.Equals(q, StringComparison.OrdinalIgnoreCase)).ThenBy(t => t.Key).Take(50).ToList();
    }

    public Track? Get(int id) => _tracks is { } t && id >= 0 && id < t.Count ? t[id] : null;
}

// --- Spotify (Web API; needs Premium + a running Spotify app as the device) ---------------------

internal sealed class Spotify(HttpClient http, string tokenFile, ILogger log)
{
    public static readonly string ClientId = Env.Str("SPOTIFY_CLIENT_ID", "").Trim();
    static readonly string ClientSecret = Env.Str("SPOTIFY_CLIENT_SECRET", "").Trim();
    public static readonly string Redirect = Env.Str("SPOTIFY_REDIRECT", "http://127.0.0.1:8080/spotify/callback").Trim();
    const string Scopes = "user-modify-playback-state user-read-playback-state";

    JsonObject? _tok = File.Exists(tokenFile) ? JsonNode.Parse(File.ReadAllText(tokenFile)) as JsonObject : null;
    string _state = "";
    public bool Active { get; private set; }

    public bool Configured => ClientId != "" && ClientSecret != "";
    public bool Connected => Configured && _tok?["refresh_token"] is not null;
    public string Describe() => !Configured ? "off" : Connected ? "connected" : "not linked (open /spotify/login)";

    public string LoginUrl()
    {
        _state = Guid.NewGuid().ToString("N");
        return "https://accounts.spotify.com/authorize?response_type=code&client_id=" + Uri.EscapeDataString(ClientId) +
               "&scope=" + Uri.EscapeDataString(Scopes) + "&redirect_uri=" + Uri.EscapeDataString(Redirect) + "&state=" + _state;
    }

    public async Task<bool> CallbackAsync(string code, string state, CancellationToken ct)
    {
        if (_state == "" || state != _state) return false;
        _state = "";
        return await TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect,
        }, ct);
    }

    async Task<bool> TokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token") { Content = new FormUrlEncodedContent(form) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientId}:{ClientSecret}")));
        using var r = await http.SendAsync(req, ct);
        if (!r.IsSuccessStatusCode) { log.LogWarning("spotify token: {Code}", (int)r.StatusCode); return false; }
        var t = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct)) as JsonObject;
        if (t is null) return false;
        t["refresh_token"] ??= _tok?["refresh_token"]?.DeepClone();
        t["expires_at"] = DateTimeOffset.UtcNow.AddSeconds(t["expires_in"]?.GetValue<int>() ?? 3600).AddMinutes(-2).ToUnixTimeSeconds();
        _tok = t;
        File.WriteAllText(tokenFile, t.ToJsonString());
        return true;
    }

    async Task<string?> AccessAsync(CancellationToken ct)
    {
        if (!Connected) return null;
        if ((_tok!["expires_at"]?.GetValue<long>() ?? 0) < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            if (!await TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = _tok["refresh_token"]!.GetValue<string>() }, ct))
                return null;
        return _tok!["access_token"]?.GetValue<string>();
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod m, string path, JsonObject? body, CancellationToken ct)
    {
        var tok = await AccessAsync(ct) ?? throw new InvalidOperationException("not connected");
        using var req = new HttpRequestMessage(m, "https://api.spotify.com/v1" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok);
        if (body is not null) req.Content = JsonContent.Create(body);
        else if (m != HttpMethod.Get) req.Content = new StringContent("");
        return await http.SendAsync(req, ct);
    }

    public async Task<(bool Ok, string Msg)> PlayAsync(string q, string type, CancellationToken ct)
    {
        if (!Configured) return (false, "not set up (needs SPOTIFY_CLIENT_ID and SPOTIFY_CLIENT_SECRET)");
        if (!Connected) return (false, "not linked yet (open /spotify/login once)");
        type = type is "artist" or "album" or "playlist" ? type : "track";
        using var s = await SendAsync(HttpMethod.Get, $"/search?type={type}&limit=1&q={Uri.EscapeDataString(q)}", null, ct);
        var item = (JsonNode.Parse(await s.Content.ReadAsStringAsync(ct))?[type + "s"]?["items"] as JsonArray)?.FirstOrDefault();
        if (item is null) return (false, $"nothing found for \"{q}\"");
        var uri = item["uri"]!.GetValue<string>();
        var name = item["name"]?.GetValue<string>() ?? q;
        if (type == "track") name += " by " + item["artists"]?[0]?["name"]?.GetValue<string>();
        var body = type == "track" ? new JsonObject { ["uris"] = new JsonArray(uri) } : new JsonObject { ["context_uri"] = uri };
        using var p = await SendAsync(HttpMethod.Put, "/me/player/play", body, ct);
        if ((int)p.StatusCode == 404) return (false, "no active Spotify device; open the Spotify app on this PC or phone first");
        if ((int)p.StatusCode == 403) return (false, "playback control needs Spotify Premium");
        if (!p.IsSuccessStatusCode) return (false, $"play failed ({(int)p.StatusCode})");
        Active = true;
        return (true, name);
    }

    public async Task ControlAsync(string cmd, CancellationToken ct)
    {
        (HttpMethod M, string Path)? call = cmd switch
        {
            "pause" or "stop" => (HttpMethod.Put, "/me/player/pause"),
            "resume" => (HttpMethod.Put, "/me/player/play"),
            "next" => (HttpMethod.Post, "/me/player/next"),
            _ => null,
        };
        if (call is null) return;
        using var r = await SendAsync(call.Value.M, call.Value.Path, null, ct);
        if (cmd == "stop") Active = false;
    }
}

// --- Home Assistant (REST API + long-lived token) -----------------------------------------------

internal sealed class HomeAssistant(HttpClient http, ILogger log)
{
    static readonly string Url = Env.Url("HA_URL", "");
    static readonly string Token = Env.Str("HA_TOKEN", "").Trim();
    static readonly string[] Domains = ["light", "switch", "fan", "climate", "cover", "lock", "media_player", "scene", "script", "input_boolean"];
    string _summary = "";
    DateTime _fetched;

    public bool Configured => Url != "" && Token != "";
    public string Describe() => Configured ? Url : "off";

    /// <summary>"light.kitchen (Kitchen) on; ..." for the prompt; refreshed every minute in the background.</summary>
    public string EntitySummary()
    {
        if (!Configured) return "";
        if (DateTime.UtcNow - _fetched > TimeSpan.FromMinutes(1)) { _fetched = DateTime.UtcNow; _ = RefreshAsync(); }
        return _summary;
    }

    async Task RefreshAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Url + "/api/states");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var r = await http.SendAsync(req);
            var states = JsonNode.Parse(await r.Content.ReadAsStringAsync()) as JsonArray ?? [];
            _summary = string.Join("; ", states.OfType<JsonObject>()
                .Where(s => Domains.Contains((s["entity_id"]?.GetValue<string>() ?? "").Split('.')[0]))
                .Take(120)
                .Select(s => $"{s["entity_id"]} ({s["attributes"]?["friendly_name"]}) {s["state"]}"));
        }
        catch (Exception e) { log.LogWarning("home assistant states: {Err}", e.Message); }
    }

    public async Task<string?> CallAsync(string service, string entity, JsonObject? data, CancellationToken ct)
    {
        if (!Configured) return "not set up (needs HA_URL and HA_TOKEN)";
        var parts = service.Split('.', 2);
        if (parts.Length != 2 || !Domains.Contains(parts[0]) && parts[0] != "homeassistant") return $"service {service} not allowed";
        var body = data?.DeepClone() as JsonObject ?? new JsonObject();
        if (entity != "") body["entity_id"] = entity;
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Url}/api/services/{parts[0]}/{parts[1]}") { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var r = await http.SendAsync(req, ct);
        _fetched = DateTime.MinValue;   // refresh states on the next turn
        return r.IsSuccessStatusCode ? null : $"{service} failed ({(int)r.StatusCode})";
    }
}
