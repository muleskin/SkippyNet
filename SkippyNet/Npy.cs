using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace SkippyNet;

/// <summary>
/// Minimal NumPy .npy reader/writer for a 2-D little-endian float32 C-order matrix — enough to
/// share RAG indexes with the Python rag/ingest.py (np.save / np.load).
/// </summary>
internal static class Npy
{
    static readonly byte[] Magic = [0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y'];

    public static (float[] Data, int Rows, int Cols) Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 10 || !bytes.AsSpan(0, 6).SequenceEqual(Magic)) throw new InvalidDataException("not a .npy file");
        int major = bytes[6];
        int headerLen, offset;
        if (major == 1) { headerLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8)); offset = 10; }
        else { headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)); offset = 12; }
        var header = Encoding.Latin1.GetString(bytes, offset, headerLen);
        if (!Regex.IsMatch(header, @"'descr':\s*'<f4'")) throw new InvalidDataException($"expected '<f4' descr: {header}");
        if (Regex.IsMatch(header, @"'fortran_order':\s*True")) throw new InvalidDataException("fortran_order arrays not supported");
        var m = Regex.Match(header, @"'shape':\s*\((\d+),\s*(\d+)\s*,?\)");
        if (!m.Success) throw new InvalidDataException($"expected a 2-D shape: {header}");
        int rows = int.Parse(m.Groups[1].Value), cols = int.Parse(m.Groups[2].Value);
        int start = offset + headerLen;
        long n = (long)rows * cols;
        if (bytes.Length - start < n * 4) throw new InvalidDataException("truncated .npy data");
        var data = new float[n];
        Buffer.BlockCopy(bytes, start, data, 0, checked((int)(n * 4)));
        if (!BitConverter.IsLittleEndian)
            for (long i = 0; i < n; i++) data[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(start + (int)i * 4));
        return (data, rows, cols);
    }

    public static void Write(string path, float[] data, int rows, int cols)
    {
        var dict = $"{{'descr': '<f4', 'fortran_order': False, 'shape': ({rows}, {cols}), }}";
        // magic(6) + version(2) + len(2) + header, padded with spaces so the total is a multiple of 64, ending '\n'.
        int total = 10 + dict.Length + 1;
        int pad = (64 - total % 64) % 64;
        var header = dict + new string(' ', pad) + "\n";
        using var fs = File.Create(path);
        fs.Write(Magic);
        fs.Write([1, 0]);
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(len, (ushort)header.Length);
        fs.Write(len);
        fs.Write(Encoding.Latin1.GetBytes(header));
        var buf = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, buf, 0, buf.Length);
        fs.Write(buf);
    }

    /// <summary>L2-normalise a vector in place (cosine similarity == dot product afterwards).</summary>
    public static void Normalize(Span<float> v)
    {
        double s = 0;
        foreach (var x in v) s += (double)x * x;
        var n = (float)Math.Sqrt(s);
        if (n == 0) return;
        for (int i = 0; i < v.Length; i++) v[i] /= n;
    }
}
