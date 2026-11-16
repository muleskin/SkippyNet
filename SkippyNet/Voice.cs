using System.Net.Http.Json;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text.Json.Nodes;

namespace SkippyNet;

/// <summary>Text-to-speech backend: returns raw L16 little-endian PCM, 24 kHz mono (empty on failure).</summary>
internal interface ITts
{
    string Name { get; }
    Task<byte[]> SynthAsync(string text, CancellationToken ct);
}

/// <summary>The original voice server (XTTS v2 + faster-whisper, Python/CUDA) over HTTP.</summary>
internal sealed class VoiceServerClient(HttpClient http, string baseUrl) : ITts
{
    public string Name => $"voice-server ({baseUrl})";

    public async Task<byte[]> SynthAsync(string text, CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync($"{baseUrl}/synth", new { text }, ct);
        return r.IsSuccessStatusCode ? await r.Content.ReadAsByteArrayAsync(ct) : [];
    }

    /// <summary>POST raw recorded audio to /asr; returns the transcript.</summary>
    public async Task<string> TranscribeAsync(byte[] audio, CancellationToken ct)
    {
        using var content = new ByteArrayContent(audio);
        content.Headers.ContentType = new("application/octet-stream");
        using var r = await http.PostAsync($"{baseUrl}/asr", content, ct);
        var node = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
        return (node?["text"]?.GetValue<string>() ?? "").Trim();
    }
}

/// <summary>
/// Local Windows SAPI voice (DEMO_TTS=sapi). Not Skippy's voice — it is the fallback that lets the
/// demo speak with no GPU and no Python voice server. Output is resampled by SAPI to 24 kHz L16 mono.
/// </summary>
internal sealed class SapiTts : ITts
{
    private readonly string? _voice = Environment.GetEnvironmentVariable("DEMO_SAPI_VOICE");
    private readonly int _rate = Math.Clamp(Env.Int("DEMO_SAPI_RATE", 1), -10, 10);
    private readonly SemaphoreSlim _gate = new(Env.Int("DEMO_TTS_CONCURRENCY", 2));

    public SapiTts()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DEMO_TTS=sapi needs Windows.");
    }

    public string Name => $"Windows SAPI ({_voice ?? "default voice"})";

    public async Task<byte[]> SynthAsync(string text, CancellationToken ct)
    {
        text = text.Trim();
        if (text.Length > 1200) text = text[..1200];
        if (text.Length == 0) return [];
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                using var synth = new SpeechSynthesizer();
                if (!string.IsNullOrWhiteSpace(_voice)) synth.SelectVoice(_voice);
                synth.Rate = _rate;
                using var ms = new MemoryStream();
                synth.SetOutputToAudioStream(ms,
                    new SpeechAudioFormatInfo(24000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                synth.Speak(text);
                synth.SetOutputToNull();
                return ms.ToArray();
            }, ct);
        }
        finally { _gate.Release(); }
    }

    public static IEnumerable<string> InstalledVoices()
    {
        using var s = new SpeechSynthesizer();
        return s.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).ToList();
    }
}
