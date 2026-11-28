using System.Buffers.Binary;

namespace Majorsilence.AppleTools;

/// <summary>
/// A macOS icon file (<c>.icns</c>): the "icns" magic and total length, then one entry per image
/// (a four-character type, its length including the 8-byte entry header, and the image), each
/// image a PNG. The set is iconutil's for an .iconset: 16 to 512 points at 1x and 2x.
/// </summary>
public static class Icns
{
    static readonly (string Type, int Pixels)[] Entries =
    [
        ("icp4", 16), ("ic11", 32), ("icp5", 32), ("ic12", 64), ("ic07", 128),
        ("ic13", 256), ("ic08", 256), ("ic14", 512), ("ic09", 512), ("ic10", 1024),
    ];

    /// <summary>An .icns with every size scaled from <paramref name="source"/> (ideally 1024 px square).</summary>
    public static byte[] Create(Png source)
    {
        var encoded = new Dictionary<int, byte[]>();
        var output = new MemoryStream();
        output.Write("icns"u8);
        output.Write(new byte[4]);
        foreach (var (type, pixels) in Entries)
        {
            if (!encoded.TryGetValue(pixels, out var png))
                encoded[pixels] = png = (source.Width == pixels && source.Height == pixels ? source : source.Resize(pixels, pixels)).Encode();
            var header = new byte[8];
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(header, 0);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)(8 + png.Length));
            output.Write(header);
            output.Write(png);
        }
        var bytes = output.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), (uint)bytes.Length);
        return bytes;
    }

    /// <summary>The entries of an .icns: type, and the image's width and height when it is a PNG.</summary>
    public static List<(string Type, int Width, int Height)> Read(byte[] data)
    {
        if (data.Length < 8 || System.Text.Encoding.ASCII.GetString(data, 0, 4) != "icns")
            throw new AppleToolException("apple-tools: not an .icns file.");
        var result = new List<(string, int, int)>();
        int off = 8, end = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)), (uint)data.Length);
        while (off + 8 <= end)
        {
            string type = System.Text.Encoding.ASCII.GetString(data, off, 4);
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(off + 4));
            if (length < 8 || off + length > end)
                throw new AppleToolException("apple-tools: malformed .icns entry.");
            var body = data.AsSpan(off + 8, length - 8);
            bool png = body.Length >= 24 && body[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a });
            result.Add((type, png ? (int)BinaryPrimitives.ReadUInt32BigEndian(body[16..]) : 0, png ? (int)BinaryPrimitives.ReadUInt32BigEndian(body[20..]) : 0));
            off += length;
        }
        return result;
    }
}
