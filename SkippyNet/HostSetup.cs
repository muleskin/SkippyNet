using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;

namespace SkippyNet;

/// <summary>Shared web-host setup: console logging, plus Windows-service lifetime + Event Log when run by the SCM.</summary>
internal static class HostSetup
{
    public static WebApplicationBuilder CreateBuilder(string logSource)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        // No-op when started from a console; under the Service Control Manager it reports
        // start/stop correctly and sends logs to the Application event log (source = logSource).
        builder.Host.UseWindowsService(o => o.ServiceName = logSource);
        builder.Host.UseSystemd();     // no-op unless started by systemd (Type=notify, journal logging)
        if (WindowsServiceHelpers.IsWindowsService())
        {
            builder.Logging.AddEventLog(new EventLogSettings { SourceName = logSource, Filter = (_, level) => level >= LogLevel.Information });
        }
        return builder;
    }

    /// <summary>
    /// Load KEY=VALUE lines from skippy.env next to the exe (or SKIPPY_ENV_FILE). Real environment
    /// variables win, so the file only fills in what is not already set. Lines starting with # are comments.
    /// </summary>
    public static string? LoadEnvFile()
    {
        var path = Environment.GetEnvironmentVariable("SKIPPY_ENV_FILE");
        if (string.IsNullOrWhiteSpace(path)) path = Path.Combine(AppContext.BaseDirectory, "skippy.env");
        if (!File.Exists(path)) return null;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line == "" || line.StartsWith('#')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 && (val[0] == '"' && val[^1] == '"' || val[0] == '\'' && val[^1] == '\'')) val = val[1..^1];
            if (Environment.GetEnvironmentVariable(key) == null) Environment.SetEnvironmentVariable(key, val);
        }
        return Path.GetFullPath(path);
    }
}
