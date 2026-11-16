using System.Reflection;

namespace SkippyNet;

/// <summary>Files built into the exe (web/** and SOUL.MD) so a single-file build needs nothing else.</summary>
internal static class Embedded
{
    static readonly Assembly Asm = typeof(Embedded).Assembly;

    public static byte[]? Bytes(string name)
    {
        using var s = Asm.GetManifestResourceStream(name);
        if (s is null) return null;
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>The file on disk if it exists, else the embedded copy, else null.</summary>
    public static Stream? OpenFile(string diskPath, string name) =>
        File.Exists(diskPath) ? File.OpenRead(diskPath) : Asm.GetManifestResourceStream(name);
}
