using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SkippyNet;

/// <summary>
/// RAG retrieval service. Loads the prebuilt vector index into RAM and
/// answers POST /retrieve with the top-k passages by cosine similarity (brute force — the index
/// is small). Returns ONLY chunk text + score: no title, page, or source.
/// </summary>
internal static class RagServer
{
    static readonly string IndexDir = Path.GetFullPath(Env.Str("RAG_INDEX_DIR", "./index"));
    static readonly string Ollama = Env.Url("OLLAMA_URL", "http://127.0.0.1:11434");
    static readonly string EmbedModel = Env.Str("RAG_EMBED_MODEL", "bge-m3");
    static readonly string Bind = Env.Str("RAG_BIND", "0.0.0.0");
    static readonly int Port = Env.Int("RAG_PORT", 8771);
    static readonly int MaxK = Env.Int("RAG_MAX_K", 8);
    static readonly int Chars = Env.Int("RAG_CHARS", 900);   // hard per-chunk cap (anti-verbatim)

    static float[] _mat = [];
    static int _rows, _dim;
    static string[] _chunks = [];
    static string? _metaModel;

    public static async Task RunAsync()
    {
        (_mat, _rows, _dim) = Npy.Read(Path.Combine(IndexDir, "embeddings.npy"));
        _chunks = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(IndexDir, "chunks.json"), Encoding.UTF8)) ?? [];
        var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(IndexDir, "meta.json"), Encoding.UTF8));
        _metaModel = meta?["model"]?.GetValue<string>();
        if (_chunks.Length != _rows) throw new InvalidDataException($"chunks.json has {_chunks.Length} entries but embeddings has {_rows} rows");

        var builder = HostSetup.CreateBuilder("SkippyRag");
        builder.WebHost.UseUrls($"http://{Bind}:{Port}");
        var app = builder.Build();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("skippy-rag");
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        log.LogInformation("loaded {Rows} chunks x {Dim} dims (model={Model})", _rows, _dim, _metaModel);

        app.MapGet("/healthz", () => Results.Json(new { ok = _mat.Length > 0, chunks = _chunks.Length, model = _metaModel }));
        app.MapPost("/retrieve", async (HttpContext ctx) =>
        {
            JsonObject data;
            try { data = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject ?? throw new JsonException(); }
            catch (JsonException) { return Results.Json(new { error = "bad json" }, statusCode: 400); }
            var q = (data["q"] is JsonValue qv && qv.TryGetValue<string>(out var s) ? s : "").Trim();
            int k = data["k"] is JsonValue kv && kv.TryGetValue<int>(out var ki) && ki != 0 ? ki : 4;
            k = Math.Min(k, MaxK);
            if (q == "" || k <= 0) return Results.Json(new { results = Array.Empty<object>() });

            float[] qvec;
            try { qvec = await EmbedAsync(http, q.Length > 1000 ? q[..1000] : q, ctx.RequestAborted); }
            catch (Exception e) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                log.LogWarning("embed failed: {Err}", e.Message);
                return Results.Json(new { error = "embed failed" }, statusCode: 502);
            }
            if (qvec.Length != _dim) return Results.Json(new { error = $"embedding dim {qvec.Length} != index dim {_dim}" }, statusCode: 502);

            var results = TopK(qvec, k).Select(t => new { text = Truncate(_chunks[t.Index], Chars), score = t.Score });
            return Results.Json(new { results });
        });

        log.LogInformation("skippy-rag on {Bind}:{Port}  index={Dir}", Bind, Port, IndexDir);
        await app.RunAsync();
    }

    static async Task<float[]> EmbedAsync(HttpClient http, string text, CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync($"{Ollama}/api/embed", new { model = EmbedModel, input = new[] { text } }, ct);
        r.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
        var v = node!["embeddings"]![0]!.AsArray().Select(x => (float)x!.GetValue<double>()).ToArray();
        Npy.Normalize(v);
        return v;
    }

    static List<(int Index, float Score)> TopK(float[] q, int k)
    {
        // Brute-force dot product (matrix rows are pre-normalised), keep the best k.
        var best = new List<(int Index, float Score)>(k + 1);
        for (int r = 0; r < _rows; r++)
        {
            var row = _mat.AsSpan(r * _dim, _dim);
            float s = 0;
            for (int i = 0; i < _dim; i++) s += row[i] * q[i];
            if (best.Count < k || s > best[^1].Score)
            {
                int pos = best.FindIndex(b => s > b.Score);
                best.Insert(pos < 0 ? best.Count : pos, (r, s));
                if (best.Count > k) best.RemoveAt(best.Count - 1);
            }
        }
        return best;
    }

    static string Truncate(string s, int n)
    {
        if (s.Length <= n) return s;
        if (n > 0 && char.IsHighSurrogate(s[n - 1])) n--;   // don't split a surrogate pair
        return s[..n];
    }
}
