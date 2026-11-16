using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace SkippyNet;

/// <summary>
/// Offline, one-time ingest of legally-owned PDFs into a local vector index.
/// Extracts text, cleans, chunks, embeds via a local Ollama embedding model, and writes a
/// normalized float32 embeddings.npy + chunks.json (+ internal titles.json, meta.json).
/// </summary>
internal static class RagIngest
{
    static readonly string Ollama = Env.Url("OLLAMA_URL", "http://127.0.0.1:11434");
    static readonly string EmbedModel = Env.Str("RAG_EMBED_MODEL", "bge-m3");
    static readonly int ChunkWordsN = Env.Int("RAG_CHUNK_WORDS", 220);
    static readonly int ChunkOverlap = Env.Int("RAG_CHUNK_OVERLAP", 40);
    static readonly int EmbedBatch = Env.Int("RAG_EMBED_BATCH", 64);

    static readonly Regex Ws = new(@"[ \t]+", RegexOptions.Compiled);
    static readonly Regex PageNum = new(@"^\s*\d{1,4}\s*$", RegexOptions.Compiled);
    static readonly Regex TitleJunk = new(@"_OceanofPDF\.com_|_-_.*|\.pdf|\s*\(\d+\)", RegexOptions.Compiled);
    static readonly JsonSerializerOptions Unicode = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(string[] args)
    {
        string books = "./books", outDir = "./index";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--books" && i + 1 < args.Length) books = args[++i];
            else if (args[i] == "--out" && i + 1 < args.Length) outDir = args[++i];
            else { Console.Error.WriteLine("usage: Skippy rag-ingest [--books DIR] [--out DIR]"); return 2; }
        }
        Directory.CreateDirectory(outDir);

        var pdfs = Directory.Exists(books)
            ? Directory.GetFiles(books, "*.pdf").Order(StringComparer.Ordinal).ToArray()
            : [];
        Console.WriteLine($"found {pdfs.Length} pdfs");

        var seen = new HashSet<string>();
        var chunks = new List<string>();
        var titles = new List<string>();     // parallel, internal only (NOT served)
        foreach (var pdf in pdfs)
        {
            var hash = Convert.ToHexStringLower(MD5.HashData(File.ReadAllBytes(pdf)));
            if (!seen.Add(hash)) { Console.WriteLine($"  skip dup: {Path.GetFileName(pdf)}"); continue; }
            var title = TitleJunk.Replace(Path.GetFileNameWithoutExtension(pdf), "").Replace('_', ' ').Trim();
            var text = ExtractText(pdf);
            int n0 = chunks.Count;
            foreach (var c in ChunkWords(text, ChunkWordsN, ChunkOverlap)) { chunks.Add(c); titles.Add(title); }
            Console.WriteLine($"  {Path.GetFileName(pdf)}: {text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length} words -> {chunks.Count - n0} chunks  [{title}]");
        }

        Console.WriteLine($"total chunks: {chunks.Count}  — embedding with {EmbedModel} ...");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(300) };
        var vecs = new List<float[]>(chunks.Count);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < chunks.Count; i += EmbedBatch)
        {
            var batch = chunks.Skip(i).Take(EmbedBatch).ToArray();
            vecs.AddRange(await EmbedBatchAsync(http, batch));
            if ((i / EmbedBatch) % 10 == 0) Console.WriteLine($"  {i + batch.Length}/{chunks.Count}  ({sw.Elapsed.TotalSeconds:0}s)");
        }

        int dim = vecs.Count > 0 ? vecs[0].Length : 0;
        var mat = new float[vecs.Count * dim];
        for (int r = 0; r < vecs.Count; r++)
        {
            if (vecs[r].Length != dim) throw new InvalidDataException($"embedding {r} has dim {vecs[r].Length}, expected {dim}");
            var row = mat.AsSpan(r * dim, dim);
            vecs[r].CopyTo(row);
            Npy.Normalize(row);
        }

        Npy.Write(Path.Combine(outDir, "embeddings.npy"), mat, vecs.Count, dim);
        File.WriteAllText(Path.Combine(outDir, "chunks.json"), JsonSerializer.Serialize(chunks, Unicode), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "titles.json"), JsonSerializer.Serialize(titles, Unicode), new UTF8Encoding(false));
        var meta = new JsonObject
        {
            ["model"] = EmbedModel, ["dim"] = dim, ["count"] = vecs.Count,
            ["chunk_words"] = ChunkWordsN, ["overlap"] = ChunkOverlap,
            ["built"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        var metaJson = meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(outDir, "meta.json"), metaJson, new UTF8Encoding(false));
        Console.WriteLine($"done: {vecs.Count} vectors x {dim} dims in {sw.Elapsed.TotalSeconds:0}s");
        Console.WriteLine(metaJson);
        return 0;
    }

    static string ExtractText(string pdfPath)
    {
        var lines = new List<string>();
        using (var doc = PdfDocument.Open(pdfPath))
        {
            foreach (var page in doc.GetPages())
            {
                foreach (var line in ContentOrderTextExtractor.GetText(page).Split('\n'))
                {
                    var s = line.Trim();
                    if (s == "") continue;
                    if (s.Contains("oceanofpdf", StringComparison.OrdinalIgnoreCase)) continue;
                    if (PageNum.IsMatch(s)) continue;              // bare page numbers
                    lines.Add(s);
                }
            }
        }
        // join, repair hyphenated line breaks, normalise whitespace
        var text = string.Join("\n", lines).Replace("-\n", "").Replace("\n", " ");
        return Ws.Replace(text, " ").Trim();
    }

    static IEnumerable<string> ChunkWords(string text, int size, int overlap)
    {
        var words = text.Split(' ');
        int step = Math.Max(1, size - overlap);
        for (int i = 0; i < words.Length; i += step)
        {
            int n = Math.Min(size, words.Length - i);
            if (n < 30) continue;                                  // drop tiny tail fragments
            yield return string.Join(' ', words, i, n);
        }
    }

    static async Task<List<float[]>> EmbedBatchAsync(HttpClient http, string[] texts)
    {
        using var r = await http.PostAsJsonAsync($"{Ollama}/api/embed", new { model = EmbedModel, input = texts });
        r.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await r.Content.ReadAsStringAsync());
        return node!["embeddings"]!.AsArray()
            .Select(e => e!.AsArray().Select(x => (float)x!.GetValue<double>()).ToArray()).ToList();
    }
}
