using System.Globalization;

namespace SkippyNet;

/// <summary>Environment-variable helpers mirroring the Python os.environ.get(...) defaults.</summary>
internal static class Env
{
    public static string Str(string name, string def)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return v ?? def;
    }

    public static int Int(string name, int def)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return v != null && int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : def;
    }

    public static double Dbl(string name, double def)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return v != null && double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : def;
    }

    /// <summary>Python: value.lower() not in ("0","false","no","off","").</summary>
    public static bool Flag(string name, string def = "0")
    {
        var v = Str(name, def).ToLowerInvariant();
        return v is not ("0" or "false" or "no" or "off" or "");
    }

    public static string Url(string name, string def) => Str(name, def).TrimEnd('/');

    /// <summary>
    /// Resolve a data directory: explicit env var wins; otherwise the first candidate that exists
    /// (next to the exe, then the working directory).
    /// </summary>
    public static string Dir(string envName, string leaf, string? upstreamRel = null)
    {
        var explicitDir = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(explicitDir)) return Path.GetFullPath(explicitDir);

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, leaf),
            Path.Combine(Directory.GetCurrentDirectory(), leaf),
        };
        if (upstreamRel != null)
        {
            // Walk up from the exe looking for <upstreamRel> (dev layout).
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && d != null; i++, d = d.Parent)
                candidates.Add(Path.Combine(d.FullName, upstreamRel));
        }
        foreach (var c in candidates)
            if (Directory.Exists(c)) return Path.GetFullPath(c);
        return Path.GetFullPath(candidates[0]);
    }
}
