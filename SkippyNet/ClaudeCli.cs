using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace SkippyNet;

/// <summary>
/// LLM backend that runs the Claude Code CLI headless (<c>claude -p</c>), so replies are billed to
/// a Claude subscription (Pro/Max) instead of the API. Auth: the CLI's own login, or a long-lived
/// token from <c>claude setup-token</c> in CLAUDE_CODE_OAUTH_TOKEN (needed when running as a service).
/// Each turn is one CLI process with tools, MCP servers, settings files and session saving off.
/// </summary>
internal sealed class ClaudeCli(string exe, string model, string effort, string configDir, TimeSpan timeout, bool web = false)
{
    public string Model => model;

    // Run from an empty folder so no project CLAUDE.md / settings are picked up.
    static readonly string WorkDir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "skippy-claude")).FullName;

    public async Task<string> ReplyAsync(string systemPrompt, IReadOnlyList<ChatMsg> history, string userText, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = WorkDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[]
                 {
                     "-p", "--output-format", "json", "--model", model,
                     "--system-prompt", systemPrompt,
                     // web on: the only tools are WebSearch/WebFetch, pre-approved (print mode can't ask)
                     "--tools", web ? "WebSearch,WebFetch" : "", "--allowedTools", web ? "WebSearch WebFetch" : "",
                     "--strict-mcp-config", "--setting-sources", "",
                     "--no-session-persistence", "--disable-slash-commands",
                 })
            psi.ArgumentList.Add(a);
        if (effort != "") { psi.ArgumentList.Add("--effort"); psi.ArgumentList.Add(effort); }
        if (configDir != "")
        {
            Directory.CreateDirectory(configDir);
            psi.Environment["CLAUDE_CONFIG_DIR"] = configDir;
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = p.StandardError.ReadToEndAsync(cts.Token);
            await p.StandardInput.WriteAsync(BuildPrompt(history, userText));
            p.StandardInput.Close();
            await p.WaitForExitAsync(cts.Token);
            var outText = await stdout;
            var errText = (await stderr).Trim();

            JsonNode? data = null;
            try { data = JsonNode.Parse(outText); } catch (System.Text.Json.JsonException) { }
            var result = data?["result"]?.GetValue<string>()?.Trim() ?? "";
            var isError = data?["is_error"]?.GetValue<bool>() ?? p.ExitCode != 0;
            if (isError || result == "")
                throw new ClaudeCliException(
                    $"claude exit {p.ExitCode}: {(result != "" ? result : errText != "" ? errText : outText.Trim())}");
            return result;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new ClaudeCliException($"claude timed out after {timeout.TotalSeconds:0}s");
        }
    }

    /// <summary>The CLI takes one prompt, so earlier turns go in as a transcript.</summary>
    static string BuildPrompt(IReadOnlyList<ChatMsg> history, string userText)
    {
        var sb = new StringBuilder();
        if (history.Count > 0)
        {
            sb.AppendLine("Conversation so far:");
            foreach (var m in history)
                sb.Append(m.Role == "assistant" ? "Skippy: " : "Human: ").AppendLine(m.Content);
            sb.AppendLine().AppendLine("The human now says:");
        }
        sb.AppendLine(userText);
        sb.AppendLine().Append("(Your reply is spoken aloud: plain text only, no markdown, emoji or stage directions, " +
                               "a few short sentences.)");
        return sb.ToString();
    }
}

internal sealed class ClaudeCliException(string message) : Exception(message);
