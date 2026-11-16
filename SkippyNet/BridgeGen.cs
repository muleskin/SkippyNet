using System.Text;

namespace SkippyNet;

/// <summary>
/// Renders the short filler ("bridge") phrases the page plays instantly while the model and
/// voice work on a reply. Uses the configured TTS backend (voice server by default,
/// or DEMO_TTS=sapi) and writes 24 kHz mono 16-bit WAVs into the bridges asset dir.
/// </summary>
internal static class BridgeGen
{
    // Our own filler lines: short, in character, and safe to say before any answer.
    static readonly string[] Phrases =
    [
        "Hmm. Give me a second, monkey.",
        "Okay, okay, I'm on it.",
        "Ooh, a question. How quaint. One moment.",
        "Thinking. Try not to touch anything.",
        "Hang on, warming up the good circuits.",
        "Right. Let me dumb this down for you.",
        "Stand by. Genius at work.",
        "One sec, I'm looking into it.",
        "Ugh, fine. Let me check.",
        "Patience. Even I need a heartbeat or two.",
        "Hold that thought, monkey.",
        "Let me see what I can do with that.",
    ];

    const int MaxBytes = 6 * 24000 * 2;   // cap each bridge to ~6s

    public static async Task<int> RunAsync(string[] args)
    {
        string voiceUrl = Env.Url("VOICE_URL", "http://127.0.0.1:8775");
        string outDir = Env.Str("OUT", "assets/bridges");
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--voice" && i + 1 < args.Length) voiceUrl = args[++i].TrimEnd('/');
            else if (args[i] == "--out" && i + 1 < args.Length) outDir = args[++i];
            else { Console.Error.WriteLine("usage: Skippy gen-bridges [--voice URL] [--out DIR]"); return 2; }
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        ITts tts = Env.Str("DEMO_TTS", "voice").Trim().ToLowerInvariant() == "sapi"
            ? new SapiTts() : new VoiceServerClient(http, voiceUrl);
        Directory.CreateDirectory(outDir);
        Console.WriteLine($"rendering with {tts.Name} -> {Path.GetFullPath(outDir)}");

        int ok = 0;
        for (int i = 0; i < Phrases.Length; i++)
        {
            byte[]? pcm = null;
            for (int attempt = 0; attempt < 2 && (pcm == null || pcm.Length == 0); attempt++)
            {
                try { pcm = await tts.SynthAsync(Phrases[i], CancellationToken.None); }
                catch (Exception e) { Console.WriteLine($"  phrase {i} attempt {attempt} failed: {e.Message}"); }
            }
            if (pcm == null || pcm.Length == 0) { Console.WriteLine($"SKIP {i}: '{Phrases[i]}'"); continue; }
            int len = Math.Min(pcm.Length, MaxBytes) & ~1;
            var path = Path.Combine(outDir, $"bridge-{i:00}.wav");
            WriteWav(path, pcm.AsSpan(0, len), 24000);
            ok++;
            Console.WriteLine($"wrote {path} ({len} bytes)");
        }
        Console.WriteLine($"done: {ok} / {Phrases.Length} bridges");
        return ok > 0 ? 0 : 1;
    }

    static void WriteWav(string path, ReadOnlySpan<byte> pcm, int rate)
    {
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs, Encoding.ASCII);
        w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
    }
}
