using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;

namespace SkippyNet;

/// <summary>
/// Skippy brain: the web app, the conversation loop, speech in and out, and the abilities.
///   - serves the PWA (web/) and avatar assets (clips, sprites, bridges),
///   - turns a push-to-talk clip or typed text into a Skippy reply via Ollama or Claude (LLM) + voice server,
///   - keeps each visitor's conversation separate (in-memory, per device id),
///   - streams the reply audio back sentence-by-sentence for low latency.
/// Public, no-login demo — per-IP rate limit, global concurrency cap, hard input-size caps.
/// </summary>
internal static class BrainServer
{
    // --- config (all via env, same names/defaults as the Python brain) ----------------------
    static readonly string OllamaUrl = Env.Url("OLLAMA_URL", "http://localhost:11434");
    static readonly string VoiceUrl = Env.Url("VOICE_URL", "http://127.0.0.1:8775");
    static readonly string RagUrl = Env.Url("RAG_URL", "http://localhost:8771");
    static readonly bool RagEnabled = Env.Flag("DEMO_RAG_ENABLED");
    static readonly int RagK = Env.Int("DEMO_RAG_K", 4);
    static readonly string QaLogFile = Env.Str("DEMO_QALOG_FILE", "");
    static readonly string DebugPassword = Env.Str("DEMO_DEBUG_PASSWORD", "");
    static readonly string Model = Env.Str("DEMO_MODEL", "qwen2.5:32b-instruct-q5_K_M");
    static readonly string StaticDir = Env.Dir("DEMO_STATIC", "web");
    static readonly string AssetsDir = Env.Dir("DEMO_ASSETS", "assets");
    static readonly int Port = Env.Int("PORT", 8080);
    static readonly string Bind = Env.Str("DEMO_BIND", "0.0.0.0");

    static readonly int NumPredict = Env.Int("DEMO_NUM_PREDICT", 160);
    static readonly int MaxSentences = Env.Int("DEMO_MAX_SENTENCES", 24);
    static readonly double Temperature = Env.Dbl("DEMO_TEMPERATURE", 0.8);
    static readonly int HistTurns = Env.Int("DEMO_HIST_TURNS", 8);
    static readonly int SessionTtl = Env.Int("DEMO_SESSION_TTL", 1800);
    static readonly int MaxAudio = Env.Int("DEMO_MAX_AUDIO", 2 * 1024 * 1024);
    static readonly int MaxText = Env.Int("DEMO_MAX_TEXT", 600);
    static readonly int MaxSessions = Env.Int("DEMO_MAX_SESSIONS", 2000);
    static readonly int MaxConcurrency = Env.Int("DEMO_MAX_CONCURRENCY", 6);
    static readonly int RateMax = Env.Int("DEMO_RATE_MAX", 20);
    static readonly int RateWindow = Env.Int("DEMO_RATE_WINDOW", 60);
    static readonly string ClientIpHeader = Env.Str("DEMO_CLIENT_IP_HEADER", "").Trim();
    static readonly bool BridgesEnabled = Env.Flag("DEMO_BRIDGES_ENABLED");
    static readonly string TtsMode = Env.Str("DEMO_TTS", "voice").Trim().ToLowerInvariant();
    // Spoken replies: on, off, or auto (on unless the voice server runs on the CPU, where XTTS is
    // too slow to wait for). Each page can override it with its voice button (X-Skippy-Speak).
    static readonly string SpeakSetting = Env.Str("DEMO_SPEAK", "auto").Trim().ToLowerInvariant();
    // LLM backend: ollama (local) or claude (Claude Code CLI on a Claude subscription).
    static readonly string LlmMode = Env.Str("DEMO_LLM", "ollama").Trim().ToLowerInvariant();
    static readonly string ClaudeExe = Env.Str("CLAUDE_EXE", "claude").Trim();
    static readonly string ClaudeModel = Env.Str("CLAUDE_MODEL", "claude-opus-5-5").Trim();
    static readonly string ClaudeEffort = Env.Str("CLAUDE_EFFORT", "low").Trim();
    static readonly string ClaudeConfigDir = Env.Str("CLAUDE_CONFIG_DIR_SKIPPY", "").Trim();
    static readonly int ClaudeTimeout = Env.Int("CLAUDE_TIMEOUT", 90);

    static string PersonaSource = "";
    static readonly string SystemPrompt = BuildSystemPrompt();

    static readonly Regex DevRe = new("[^A-Za-z0-9_-]", RegexOptions.Compiled);
    static readonly Regex AssetRe = new(@"^[A-Za-z0-9._-]{1,80}$", RegexOptions.Compiled);
    static readonly Regex SentenceSplit = new(@"(?<=[.!?])\s+", RegexOptions.Compiled);

    static readonly JsonSerializerOptions LogJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly FileExtensionContentTypeProvider Mime = new();
    static readonly object QaLogLock = new();

    static readonly SessionStore Sessions = new(MaxSessions, HistTurns * 2);
    static readonly ConcurrentDictionary<string, Queue<double>> Rate = new();
    static readonly SemaphoreSlim TurnGate = new(MaxConcurrency, MaxConcurrency);

    static HttpClient _http = null!;
    static VoiceServerClient _voice = null!;
    static ITts _tts = null!;
    static ClaudeCli? _claude;
    static string LlmName => _claude is null ? $"ollama {Model}" : $"claude {_claude.Model}";
    static ILogger _log = null!;

    static string BuildSystemPrompt()
    {
        // Persona: SOUL.MD (copied next to the exe at build time) by default. DEMO_PERSONA_FILE
        // points at another file, or "builtin" selects the short fallback in PersonaText.cs.
        var persona = PersonaText.Persona;
        PersonaSource = "built-in fallback";
        var personaFile = Env.Str("DEMO_PERSONA_FILE", Path.Combine(AppContext.BaseDirectory, "SOUL.MD")).Trim();
        // single-file build: no SOUL.MD next to the exe, use the copy inside it
        if (Environment.GetEnvironmentVariable("DEMO_PERSONA_FILE") is null && !File.Exists(personaFile)
            && Embedded.Bytes("SOUL.MD") is { } soul)
        {
            var t = Encoding.UTF8.GetString(soul).Trim().TrimStart('\uFEFF');
            if (t != "") { PersonaSource = "SOUL.MD (built into the exe)"; return t; }
        }
        if (personaFile != "" && !personaFile.Equals("builtin", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var text = File.ReadAllText(personaFile, Encoding.UTF8).Trim();
                if (text != "") { persona = text; PersonaSource = Path.GetFullPath(personaFile); }
            }
            catch (Exception e) { Console.Error.WriteLine($"persona file {personaFile} unreadable ({e.Message}); using built-in persona"); }
        }
        // The persona file is the whole system prompt: no universe-lore block (lore.txt was dropped)
        return persona;
    }

    public static async Task RunAsync()
    {
        var builder = HostSetup.CreateBuilder("Skippy");
        builder.WebHost.UseUrls($"http://{Bind}:{Port}");
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = MaxAudio;
            k.AddServerHeader = false;
        });

        var app = builder.Build();
        _log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("skippy.brain");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        _voice = new VoiceServerClient(_http, VoiceUrl);
        _tts = TtsMode == "sapi" ? new SapiTts() : _voice;
        if (LlmMode == "claude")
            _claude = new ClaudeCli(ClaudeExe, ClaudeModel, ClaudeEffort, ClaudeConfigDir, TimeSpan.FromSeconds(ClaudeTimeout), Abilities.WebSearch);

        Abilities.Init(_http, _log);
        AlertPush.Start(_http, _log);
        app.Use(SecurityHeaders);

        app.MapGet("/", () => StaticFile("index.html", "text/html; charset=utf-8"));
        app.MapGet("/healthz", () => Results.Json(new { ok = true, model = LlmName, sessions = Sessions.Count }));
        MapStatic(app, "app.js", "application/javascript");
        MapStatic(app, "orb.js", "application/javascript");
        MapStatic(app, "style.css", "text/css");
        MapStatic(app, "manifest.webmanifest", "application/manifest+json");
        MapStatic(app, "sw.js", "application/javascript");
        MapStatic(app, "icon-192.png", "image/png");
        MapStatic(app, "icon-512.png", "image/png");
        app.MapPost("/api/talk", ApiTalk);
        app.MapPost("/api/say", ApiSay);
        app.MapGet("/api/bridges", ListBridges);
        app.MapGet("/bridges/{name}", (string name) => Asset("bridges", name));
        app.MapGet("/api/alerts", ApiAlerts);
        app.MapPost("/api/alerts/{id}/speak", ApiAlertSpeak);
        app.MapPost("/api/alerts/{id}/done", (HttpContext ctx, string id) =>
        {
            Abilities.Alerts.Done(id);
            return Results.Json(new { ok = true });
        });
        // desktop agent (Skippy agent) + the page's remote control for it
        app.MapPost("/api/agent/sync", async (HttpContext ctx) =>
        {
            if (!IsLoopback(ctx)) return Results.StatusCode(403);
            JsonObject? body = null;
            try { body = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject; }
            catch (JsonException) { }
            return Results.Text(AgentHub.Sync(body).ToJsonString(), "application/json");
        });
        app.MapPost("/api/agent/alerts/{id}/speak", async (HttpContext ctx, string id) =>
        {
            if (!IsLoopback(ctx)) { ctx.Response.StatusCode = 403; return; }
            await ApiAlertSpeak(ctx, id);
        });
        app.MapPost("/api/agent/alerts/{id}/done", (HttpContext ctx, string id) =>
        {
            if (!IsLoopback(ctx)) return Results.StatusCode(403);
            Abilities.Alerts.Done(id);
            return Results.Json(new { ok = true });
        });
        app.MapGet("/api/speech", async () =>
        {
            var (speak, why) = await SpeechDefaultAsync();
            return Results.Json(new { speak, why });
        });
        app.MapGet("/api/player", () => Results.Text(AgentHub.Player().ToJsonString(), "application/json"));
        app.MapPost("/api/player/duck", (HttpContext ctx) =>
        {
            AgentHub.Duck(ctx.Request.Query["on"] == "1");
            return Results.Json(new { ok = true });
        });
        app.MapPost("/api/player/{cmd}", (string cmd) =>
        {
            cmd = cmd.ToLowerInvariant();
            if (cmd is not ("pause" or "resume" or "stop" or "next" or "louder" or "quieter")) return Results.StatusCode(400);
            AgentHub.Send(new JsonObject { ["do"] = "media", ["cmd"] = cmd });
            return Results.Json(new { ok = true });
        });
        app.MapGet("/music/{id:int}", (int id) =>
        {
            var t = Abilities.Music.Get(id);
            if (t is null || !File.Exists(t.Path)) return Results.Text("not found", statusCode: 404);
            if (!Mime.TryGetContentType(t.Path, out var mt)) mt = "application/octet-stream";
            return Results.File(t.Path, mt, enableRangeProcessing: true);
        });
        app.MapGet("/spotify/login", () => Abilities.Spotify.Configured
            ? Results.Redirect(Abilities.Spotify.LoginUrl())
            : Results.Text("Spotify isn't set up: put SPOTIFY_CLIENT_ID and SPOTIFY_CLIENT_SECRET in skippy.env and restart.", statusCode: 400));
        app.MapGet("/spotify/callback", async (HttpContext ctx) =>
        {
            var ok = await Abilities.Spotify.CallbackAsync(ctx.Request.Query["code"].ToString(), ctx.Request.Query["state"].ToString(), ctx.RequestAborted);
            return Results.Text(ok ? "Spotify linked. You can close this tab and ask Skippy to play something."
                                   : "Spotify linking failed. Try /spotify/login again.", "text/plain");
        });
        app.MapGet("/debug", DebugPage);
        app.MapGet("/debug/data", DebugData);

        var sweeper = SweepLoop(app.Lifetime.ApplicationStopping);

        _log.LogInformation("skippy demo brain on :{Port}  llm={Llm} voice={Voice} tts={Tts}",
            Port, _claude is null ? $"ollama {Model} @ {OllamaUrl}" : $"claude {ClaudeModel} (effort {ClaudeEffort}) via {ClaudeExe}",
            VoiceUrl, _tts.Name);
        _log.LogInformation("web={Web}  assets={Assets}  rag={Rag}", StaticDir, AssetsDir, RagEnabled ? RagUrl : "off");
        _log.LogInformation("persona={Persona}", PersonaSource);

        await app.RunAsync();
        await sweeper;
    }

    // --- per-visitor state -------------------------------------------------------------------

    static string ClientIp(HttpContext ctx)
    {
        if (ClientIpHeader != "" && ctx.Request.Headers.TryGetValue(ClientIpHeader, out var v) && !string.IsNullOrEmpty(v))
            return v.ToString().Split(',')[0].Trim();
        return ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
    }

    static bool RateOk(string ip)
    {
        var now = Now();
        var dq = Rate.GetOrAdd(ip, _ => new Queue<double>());
        lock (dq)
        {
            while (dq.Count > 0 && now - dq.Peek() > RateWindow) dq.Dequeue();
            if (dq.Count >= RateMax) return false;
            dq.Enqueue(now);
            return true;
        }
    }

    static (string Id, bool IsNew) DeviceId(HttpContext ctx)
    {
        static string Clean(string? s) { var c = DevRe.Replace(s ?? "", ""); return c.Length > 64 ? c[..64] : c; }
        var raw = Clean(ctx.Request.Headers["X-Device-Id"].ToString());
        if (raw != "") return (raw, false);
        var ck = Clean(ctx.Request.Cookies["dev"]);
        if (ck != "") return (ck, false);
        return (Guid.NewGuid().ToString("N"), true);
    }

    static async Task SweepLoop(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(300), stop);
                Sessions.Sweep(Now() - SessionTtl);
                foreach (var (ip, dq) in Rate)
                    lock (dq) if (dq.Count == 0 || Now() - dq.Last() > RateWindow) Rate.TryRemove(ip, out _);
            }
        }
        catch (OperationCanceledException) { }
    }

    static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    // --- LLM -----------------------------------------------------------------------------------

    /// <summary>Top-k canon passages from the optional RAG service. Fail-open: any error → "".</summary>
    static async Task<string> RetrieveAsync(string userText, CancellationToken ct)
    {
        if (!RagEnabled) return "";
        JsonNode? data;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var r = await _http.PostAsJsonAsync($"{RagUrl}/retrieve", new { q = userText, k = RagK }, cts.Token);
            if (!r.IsSuccessStatusCode) return "";
            data = JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token));
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogInformation("rag retrieve skipped: {Err}", e.Message);
            return "";
        }
        var passages = (data?["results"] as JsonArray ?? [])
            .Select(x => x?["text"] is JsonValue t && t.TryGetValue<string>(out var s) ? s.Trim() : "")
            .Where(s => s != "").ToList();
        if (passages.Count == 0) return "";
        var joined = string.Join("\n---\n", passages);
        if (joined.Length > 3500) joined = joined[..3500];
        return "CANON MEMORY (background facts you happen to remember about your universe). " +
               "Use ONLY to keep your answer accurate. Reword everything in your own Skippy " +
               "voice — NEVER quote it verbatim, reproduce long passages, mention books, " +
               "chapters, pages, or that you are recalling anything:\n\n" + joined;
    }

    /// <summary>One LLM call: persona + abilities as system, earlier turns, then this turn's text.</summary>
    static async Task<string> LlmAsync(string canon, IReadOnlyList<ChatMsg> history, string userText, CancellationToken ct)
    {
        var system = SystemPrompt + Abilities.Instructions(_claude is not null) + (canon == "" ? "" : "\n\n" + canon);
        if (_claude is not null) return await _claude.ReplyAsync(system, history, userText, ct);

        var messages = new List<object> { new { role = "system", content = system } };
        messages.AddRange(history.Select(m => (object)new { role = m.Role, content = m.Content }));
        messages.Add(new { role = "user", content = userText });
        var payload = new
        {
            model = Model,
            stream = false,
            options = new { num_predict = NumPredict, temperature = Temperature },
            messages,
        };
        using var r = await _http.PostAsJsonAsync($"{OllamaUrl}/api/chat", payload, ct);
        try
        {
            var data = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
            if (data?["message"]?["content"] is JsonValue c && c.TryGetValue<string>(out var str)) return str.Trim();
            if (data?["error"] is JsonNode err) _log.LogWarning("ollama error: {Err}", err.ToJsonString());
        }
        catch (JsonException) { }
        return "";
    }

    /// <summary>
    /// A turn: ask the LLM, run any actions it asked for, and when an action brings back information
    /// (weather, a failure) ask once more with that result so Skippy can say it.
    /// </summary>
    static async Task<(string Reply, bool RagUsed, JsonArray Actions)> ReplyAsync(string deviceId, string userText, CancellationToken ct)
    {
        var s = Sessions.Get(deviceId, Now());
        var canon = await RetrieveAsync(userText, ct);
        await s.Lock.WaitAsync(ct);
        try
        {
            var history = s.Messages.ToList();
            var withContext = Abilities.Context(deviceId) + "\n\n" + userText;
            var raw = await LlmAsync(canon, history, withContext, ct);
            var (spoken, actions) = Abilities.Parse(raw);
            var run = actions.Count > 0 ? await Abilities.RunAsync(deviceId, actions, ct) : new Abilities.RunResult([], null);
            run = run with { Client = AgentHub.Route(run.Client) };
            if (actions.Count > 0) _log.LogInformation("actions: {Actions}", string.Join(" ", actions.Select(a => a.ToJsonString())));
            if (run.Info is not null)
            {
                var follow = withContext + "\n\n[Result of what you just did, not said by the human]\n" + run.Info +
                             "\nNow answer the human, in character and briefly, using this. No action lines this time.";
                var raw2 = await LlmAsync(canon, history, follow, ct);
                spoken = Abilities.Parse(raw2).Spoken;
            }
            if (spoken == "") spoken = actions.Count > 0 ? "Done, monkey." : "Ugh. My genius briefly exceeded this puny device. Try again, monkey.";
            s.Append(new ChatMsg("user", userText));
            s.Append(new ChatMsg("assistant", spoken));
            return (spoken, canon != "", run.Client);
        }
        finally { s.Lock.Release(); }
    }

    /// <summary>Optional JSONL Q&amp;A log (truncated device id). Disabled when DEMO_QALOG_FILE is empty.</summary>
    static void QaLog(string deviceId, string question, string reply, bool ragUsed)
    {
        if (QaLogFile == "") return;
        try
        {
            var rec = new JsonObject
            {
                ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["dev"] = deviceId.Length > 8 ? deviceId[..8] : deviceId,
                ["q"] = question,
                ["a"] = reply,
                ["rag"] = ragUsed,
            };
            var line = rec.ToJsonString(LogJson) + "\n";
            lock (QaLogLock) File.AppendAllText(QaLogFile, line, new UTF8Encoding(false));
        }
        catch (Exception e) { _log.LogWarning("qa_log write failed: {Err}", e.Message); }
    }

    static List<string> SplitSentences(string text)
    {
        text = text.Trim();
        var parts = SentenceSplit.Split(text).Select(p => p.Trim()).Where(p => p != "").Take(MaxSentences).ToList();
        return parts.Count > 0 ? parts : [text];
    }

    // --- turn ------------------------------------------------------------------------------------

    static async Task<IResult?> DoTurnAsync(HttpContext ctx, string userText, string transcript)
    {
        var (deviceId, isNew) = DeviceId(ctx);
        if (!await TurnGate.WaitAsync(TimeSpan.FromMilliseconds(50)))
            return Results.Json(new { error = "Skippy is busy being magnificent — try again in a moment." }, statusCode: 503);
        try
        {
            var ct = ctx.RequestAborted;
            string reply; bool ragUsed; JsonArray actions;
            try { (reply, ragUsed, actions) = await ReplyAsync(deviceId, userText, ct); }
            catch (Exception e) when (e is HttpRequestException or ClaudeCliException or System.ComponentModel.Win32Exception)
            {
                _log.LogWarning("llm call failed: {Err}", e.Message);
                return Results.Json(new { error = "llm failed" }, statusCode: 502);
            }
            QaLog(deviceId, userText, reply, ragUsed);

            var speak = await WantsSpeechAsync(ctx);
            var resp = ctx.Response;
            resp.StatusCode = 200;
            resp.ContentType = "audio/L16; rate=24000; channels=1";
            resp.Headers["X-Skippy-Spoken"] = speak ? "1" : "0";
            resp.Headers["X-Skippy-Reply"] = B64(reply);
            resp.Headers["X-Skippy-Transcript"] = B64(transcript);
            if (actions.Count > 0) resp.Headers["X-Skippy-Actions"] = B64(actions.ToJsonString());
            resp.Headers["X-Sample-Rate"] = "24000";
            resp.Headers.CacheControl = "no-store";
            if (isNew)
                resp.Cookies.Append("dev", deviceId, new CookieOptions
                {
                    MaxAge = TimeSpan.FromDays(60), HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = true, Path = "/",
                });
            try
            {
                await resp.StartAsync(ct);
                foreach (var sentence in speak ? SplitSentences(reply) : [])
                {
                    byte[] pcm;
                    try { pcm = await _tts.SynthAsync(sentence, ct); }
                    catch (Exception e) when (e is not OperationCanceledException) { _log.LogWarning("synth failed: {Err}", e.Message); pcm = []; }
                    if (pcm.Length > 0)
                    {
                        await resp.Body.WriteAsync(pcm, ct);
                        await resp.Body.FlushAsync(ct);
                    }
                }
                await resp.CompleteAsync();
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                _log.LogInformation("client disconnected mid-stream");
            }
            return null; // response already written
        }
        finally { TurnGate.Release(); }
    }

    static async Task ApiTalk(HttpContext ctx)
    {
        if (!RateOk(ClientIp(ctx))) { await Results.Json(new { error = "slow down, monkey" }, statusCode: 429).ExecuteAsync(ctx); return; }
        byte[] blob;
        try
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            blob = ms.ToArray();
        }
        catch (BadHttpRequestException e) when (e.StatusCode == 413)
        {
            await Results.Json(new { error = "too large" }, statusCode: 413).ExecuteAsync(ctx); return;
        }
        if (blob.Length == 0) { await Results.Json(new { error = "empty audio" }, statusCode: 400).ExecuteAsync(ctx); return; }

        string text;
        try { text = await _voice.TranscribeAsync(blob, ctx.RequestAborted); }
        catch (Exception e) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            _log.LogWarning("asr call failed: {Err}", e.Message);
            await Results.Json(new { error = "asr failed" }, statusCode: 502).ExecuteAsync(ctx); return;
        }
        if (text == "") { await Results.Json(new { error = "no speech" }, statusCode: 422).ExecuteAsync(ctx); return; }
        if (text.Length > MaxText) text = text[..MaxText];
        var r = await DoTurnAsync(ctx, text, text);
        if (r != null) await r.ExecuteAsync(ctx);
    }

    // --- spoken replies on/off ---------------------------------------------------------------------

    static (bool Value, string Why, DateTime At) _speechDefault = (true, "", DateTime.MinValue);

    /// <summary>The server-wide default: DEMO_SPEAK, or for "auto" whether the voice server runs on a GPU.</summary>
    static async Task<(bool Speak, string Why)> SpeechDefaultAsync()
    {
        if (SpeakSetting is "on" or "1" or "true") return (true, "DEMO_SPEAK=on");
        if (SpeakSetting is "off" or "0" or "false") return (false, "DEMO_SPEAK=off");
        if (TtsMode != "voice") return (true, "local voice");
        if (DateTime.UtcNow - _speechDefault.At < TimeSpan.FromSeconds(60)) return (_speechDefault.Value, _speechDefault.Why);
        bool value = true; string why = "voice server";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var h = JsonNode.Parse(await _http.GetStringAsync(VoiceUrl + "/healthz", cts.Token));
            var device = h?["device"]?.GetValue<string>() ?? "";
            if (device.Equals("cpu", StringComparison.OrdinalIgnoreCase)) { value = false; why = "voice server is on the CPU"; }
            else if (device != "") why = $"voice server on {device}";
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { why = "voice server unreachable"; }
        _speechDefault = (value, why, DateTime.UtcNow);
        return (value, why);
    }

    /// <summary>This request's choice (X-Skippy-Speak: 1/0 from the page's voice button), else the default.</summary>
    static async Task<bool> WantsSpeechAsync(HttpContext ctx)
    {
        var h = ctx.Request.Headers["X-Skippy-Speak"].ToString();
        if (h == "1") return true;
        if (h == "0") return false;
        return (await SpeechDefaultAsync()).Speak;
    }

    /// <summary>Only the desktop agent on this PC may use /api/agent/*.</summary>
    static bool IsLoopback(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip);

    /// <summary>The device's pending timers/alarms/reminders; the page counts down and rings them.</summary>
    static IResult ApiAlerts(HttpContext ctx)
    {
        var dev = DeviceId(ctx).Id;
        return Results.Json(new
        {
            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            agent = AgentHub.Online,
            alerts = Abilities.Alerts.List(dev).Select(a => new { id = a.Id, kind = a.Kind, label = a.Label, due = a.Due }),
        });
    }

    /// <summary>Speaks an alert's stored announcement (no LLM); only text the server wrote itself.</summary>
    static async Task ApiAlertSpeak(HttpContext ctx, string id)
    {
        var a = Abilities.Alerts.Get(DeviceId(ctx).Id, id);
        if (a is null) { ctx.Response.StatusCode = 404; return; }
        if (!await WantsSpeechAsync(ctx)) { ctx.Response.StatusCode = 204; return; }   // voice off: chime only
        ctx.Response.ContentType = "audio/L16; rate=24000; channels=1";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Skippy-Reply"] = B64(a.Say);
        try
        {
            var pcm = await _tts.SynthAsync(a.Say, ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(pcm, ctx.RequestAborted);
        }
        catch (Exception e) when (e is not OperationCanceledException) { _log.LogWarning("alert synth failed: {Err}", e.Message); }
    }

    static async Task ApiSay(HttpContext ctx)
    {
        if (!RateOk(ClientIp(ctx))) { await Results.Json(new { error = "slow down, monkey" }, statusCode: 429).ExecuteAsync(ctx); return; }
        string text;
        try
        {
            var data = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            if (data is not JsonObject obj) throw new JsonException();
            text = (obj["text"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            await Results.Json(new { error = "bad json" }, statusCode: 400).ExecuteAsync(ctx); return;
        }
        if (text == "") { await Results.Json(new { error = "no text" }, statusCode: 400).ExecuteAsync(ctx); return; }
        if (text.Length > MaxText) { await Results.Json(new { error = "too long" }, statusCode: 413).ExecuteAsync(ctx); return; }
        var r = await DoTurnAsync(ctx, text, "");
        if (r != null) await r.ExecuteAsync(ctx);
    }

    // --- static + assets -----------------------------------------------------------------------

    static IResult FileOr404(string path, string contentType, string cacheControl) =>
        File.Exists(path) ? new CachedFile(path, contentType, cacheControl) : Results.Text("not found", statusCode: 404);

    static void MapStatic(WebApplication app, string name, string ctype) =>
        app.MapGet("/" + name, () => StaticFile(name, ctype));

    /// <summary>A web/ file: from disk if there (DEMO_STATIC or next to the exe), else the copy inside the exe.</summary>
    static IResult StaticFile(string name, string ctype)
    {
        var path = Path.Combine(StaticDir, name);
        if (File.Exists(path)) return new CachedFile(path, ctype, "no-cache");
        var bytes = Embedded.Bytes("web/" + name);
        return bytes is null ? Results.Text("not found", statusCode: 404) : new EmbeddedFile(bytes, ctype);
    }

    sealed class EmbeddedFile(byte[] bytes, string ctype) : IResult
    {
        public Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.ContentType = ctype;
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.ContentLength = bytes.Length;
            return ctx.Response.Body.WriteAsync(bytes).AsTask();
        }
    }

    static IResult Asset(string sub, string name)
    {
        if (!AssetRe.IsMatch(name)) return Results.Text("bad name", statusCode: 400);
        var root = Path.GetFullPath(AssetsDir);
        var full = Path.GetFullPath(Path.Combine(root, sub, name));
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Results.Text("bad path", statusCode: 400);
        if (!File.Exists(full)) return Results.Text("not found", statusCode: 404);
        if (!Mime.TryGetContentType(full, out var ct)) ct = "application/octet-stream";
        return new CachedFile(full, ct, "public, max-age=86400");
    }

    static IResult ListBridges()
    {
        var d = Path.Combine(AssetsDir, "bridges");
        string[] files = BridgesEnabled && Directory.Exists(d)
            ? Directory.GetFiles(d, "*.wav").Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray()
            : [];
        return new WithCache(Results.Json(new { bridges = files }), "public, max-age=300");
    }

    // --- optional read-only debug console --------------------------------------------------------

    static bool DebugAuthed(HttpContext ctx)
    {
        var hdr = ctx.Request.Headers.Authorization.ToString();
        if (!hdr.StartsWith("Basic ", StringComparison.Ordinal)) return false;
        string raw;
        try { raw = Encoding.UTF8.GetString(Convert.FromBase64String(hdr[6..])); }
        catch (FormatException) { return false; }
        var i = raw.IndexOf(':');
        var pw = i >= 0 ? raw[(i + 1)..] : "";       // any username; only the password matters
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pw), Encoding.UTF8.GetBytes(DebugPassword));
    }

    static IResult? DebugGate(HttpContext ctx)
    {
        if (DebugPassword == "") return Results.Text("Not found", statusCode: 404);
        if (!DebugAuthed(ctx))
        {
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"skippy-debug\"";
            return Results.Text("Auth required", statusCode: 401);
        }
        return null;
    }

    static IResult DebugPage(HttpContext ctx)
    {
        if (DebugGate(ctx) is { } gate) return gate;
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.ContentSecurityPolicy =
            "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'";
        return Results.Content(PersonaText.DebugHtml, "text/html; charset=utf-8");
    }

    sealed record Turn(long ts, string q, string a, bool rag);
    sealed class Convo(string dev, long ts)
    {
        public string dev { get; } = dev;
        public List<Turn> turns { get; } = [];
        public long first { get; set; } = ts;
        public long last { get; set; } = ts;
        public int rag { get; set; }
    }

    static IResult DebugData(HttpContext ctx, string? q, string? page)
    {
        if (DebugGate(ctx) is { } gate) return gate;
        var rows = LoadQa();
        var convos = new Dictionary<string, Convo>();
        var order = new List<Convo>();
        foreach (var r in rows)
        {
            var dev = r.Str("dev"); if (dev == "") dev = "?";
            long ts = r.Long("ts");
            if (!convos.TryGetValue(dev, out var c)) { c = new Convo(dev, ts); convos[dev] = c; order.Add(c); }
            bool rag = r.Bool("rag");
            c.turns.Add(new Turn(ts, r.Str("q"), r.Str("a"), rag));
            c.first = Math.Min(c.first, ts);
            c.last = Math.Max(c.last, ts);
            if (rag) c.rag++;
        }
        IEnumerable<Convo> list = order.OrderByDescending(c => c.last);
        var needle = (q ?? "").Trim().ToLowerInvariant();
        if (needle != "")
            list = list.Where(c => c.turns.Any(t => t.q.ToLowerInvariant().Contains(needle) || t.a.ToLowerInvariant().Contains(needle)));
        var all = list.ToList();

        int pg = int.TryParse(page ?? "1", out var p) ? Math.Max(1, p) : 1;
        const int per = 15;
        int total = all.Count;
        int pages = Math.Max(1, (total + per - 1) / per);
        pg = Math.Min(pg, pages);
        var window = all.Skip((pg - 1) * per).Take(per).ToList();
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Json(new
        {
            page = pg, pages, total_convos = total,
            total_turns = rows.Count, rag_turns = rows.Count(r => r.Bool("rag")),
            convos = window,
        });
    }

    static List<JsonObject> LoadQa()
    {
        var rows = new List<JsonObject>();
        if (QaLogFile == "" || !File.Exists(QaLogFile)) return rows;
        string[] lines;
        lock (QaLogLock) lines = File.ReadAllLines(QaLogFile, Encoding.UTF8);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line == "") continue;
            try { if (JsonNode.Parse(line) is JsonObject o) rows.Add(o); } catch (JsonException) { }
        }
        return rows;
    }

    static string Str(this JsonObject o, string k) =>
        o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static long Long(this JsonObject o, string k) =>
        o[k] is JsonValue v ? (v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : 0) : 0;
    static bool Bool(this JsonObject o, string k) =>
        o[k] is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<long>(out var n) && n != 0);

    // --- middleware ----------------------------------------------------------------------------

    static Task SecurityHeaders(HttpContext ctx, Func<Task> next)
    {
        ctx.Response.OnStarting(() =>
        {
            var h = ctx.Response.Headers;
            void SetDefault(string k, string v) { if (!h.ContainsKey(k)) h[k] = v; }
            SetDefault("X-Content-Type-Options", "nosniff");
            SetDefault("X-Frame-Options", "DENY");
            SetDefault("Referrer-Policy", "no-referrer");
            SetDefault("Permissions-Policy", "microphone=(self), camera=(), geolocation=()");
            SetDefault("Content-Security-Policy",
                "default-src 'self'; img-src 'self' data:; media-src 'self' http: https: blob:; script-src 'self'; " +
                "style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'");
            return Task.CompletedTask;
        });
        return next();
    }

    /// <summary>File result with a Cache-Control header and HTTP range support (needed for mp4 seeking).</summary>
    sealed class CachedFile(string path, string contentType, string cacheControl) : IResult
    {
        public Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.Headers.CacheControl = cacheControl;
            return Results.File(path, contentType, enableRangeProcessing: true).ExecuteAsync(ctx);
        }
    }

    sealed class WithCache(IResult inner, string cacheControl) : IResult
    {
        public Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.Headers.CacheControl = cacheControl;
            return inner.ExecuteAsync(ctx);
        }
    }
}

internal sealed record ChatMsg(string Role, string Content);

internal sealed class Session(int maxMessages)
{
    private readonly Queue<ChatMsg> _messages = new();
    public SemaphoreSlim Lock { get; } = new(1, 1);
    public double Ts { get; set; }

    /// <summary>Snapshot (callers hold <see cref="Lock"/>).</summary>
    public IReadOnlyCollection<ChatMsg> Messages => _messages.ToArray();

    public void Append(ChatMsg m)
    {
        _messages.Enqueue(m);
        while (_messages.Count > maxMessages) _messages.Dequeue();
    }
}

/// <summary>LRU-capped, TTL-swept per-device sessions (Python: OrderedDict + sweeper).</summary>
internal sealed class SessionStore(int maxSessions, int maxMessages)
{
    private readonly Dictionary<string, LinkedListNode<(string Key, Session S)>> _map = new();
    private readonly LinkedList<(string Key, Session S)> _lru = new();

    public int Count { get { lock (_map) return _map.Count; } }

    public Session Get(string id, double now)
    {
        lock (_map)
        {
            if (_map.TryGetValue(id, out var node)) { _lru.Remove(node); _lru.AddLast(node); }
            else { node = _lru.AddLast((id, new Session(maxMessages))); _map[id] = node; }
            node.Value.S.Ts = now;
            while (_map.Count > maxSessions)
            {
                var oldest = _lru.First!;
                _lru.RemoveFirst();
                _map.Remove(oldest.Value.Key);
            }
            return node.Value.S;
        }
    }

    public void Sweep(double cutoff)
    {
        lock (_map)
        {
            for (var n = _lru.First; n != null;)
            {
                var next = n.Next;
                if (n.Value.S.Ts < cutoff) { _lru.Remove(n); _map.Remove(n.Value.Key); }
                n = next;
            }
        }
    }
}
