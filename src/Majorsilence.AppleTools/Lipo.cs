using System.Buffers.Binary;
using System.Text;

namespace Majorsilence.AppleTools;

/// <summary>
/// Universal ("fat") Mach-O files, as Apple's lipo makes them: a big-endian header listing each
/// architecture's slice, then the thin files, each at an offset aligned to its own alignment.
/// The workload creates them for builds with several RuntimeIdentifiers (an arm64 + x86_64
/// simulator app) and prints their architectures with <c>lipo -info</c>.
/// </summary>
public static class Lipo
{
    public const uint FatMagic = 0xcafebabe;
    const uint MhMagic64 = 0xfeedfacf, MhMagic = 0xfeedface;
    const int CpuTypeArm64 = 0x0100000c;
    /// <summary>codesign lays a signed universal file out again with at least 16 KiB alignment.</summary>
    public const int SignedMinimumAlign = 14;

    public sealed record Slice(int CpuType, int CpuSubtype, int Align, byte[] Data);

    public static bool IsFat(ReadOnlySpan<byte> data) => data.Length >= 8 && BinaryPrimitives.ReadUInt32BigEndian(data) == FatMagic;

    /// <summary>The slices of a universal file, or the file as its only slice when it is thin.</summary>
    public static List<Slice> Slices(byte[] data)
    {
        if (!IsFat(data))
            return [ThinSlice(data)];
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
        if (count <= 0 || 8 + count * 20 > data.Length)
            throw new AppleToolException("apple-tools: lipo: malformed universal file header.");
        var slices = new List<Slice>();
        for (int i = 0; i < count; i++)
        {
            var e = data.AsSpan(8 + i * 20, 20);
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(e[8..]), size = BinaryPrimitives.ReadUInt32BigEndian(e[12..]);
            if ((ulong)offset + size > (ulong)data.Length)
                throw new AppleToolException("apple-tools: lipo: a slice extends past the end of the file.");
            slices.Add(new Slice(BinaryPrimitives.ReadInt32BigEndian(e), BinaryPrimitives.ReadInt32BigEndian(e[4..]),
                (int)BinaryPrimitives.ReadUInt32BigEndian(e[16..]), data.AsSpan((int)offset, (int)size).ToArray()));
        }
        return slices;
    }

    /// <summary>A thin Mach-O as a slice: its CPU type and subtype, and lipo's alignment for it.</summary>
    public static Slice ThinSlice(byte[] data)
    {
        if (data.Length < 28)
            throw new AppleToolException("apple-tools: lipo: not a Mach-O file.");
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (magic is not (MhMagic64 or MhMagic))
            throw new AppleToolException("apple-tools: lipo: not a Mach-O file (only little-endian thin Mach-O files and universal files are supported).");
        int cpu = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        int sub = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        return new Slice(cpu, sub, Alignment(cpu), data);
    }

    /// <summary>
    /// lipo's alignment for a thin file: the architecture's page size, 2^14 for arm64 and 2^12
    /// otherwise (checked against Apple's lipo on executables and dylibs).
    /// </summary>
    static int Alignment(int cpuType) => cpuType is CpuTypeArm64 or 0x0200000c ? 14 : 12;

    /// <summary>
    /// A universal file of <paramref name="slices"/>, laid out as lipo does: slices sorted by
    /// alignment with arm64 last, each at the next offset aligned to its own alignment.
    /// </summary>
    public static byte[] Create(IEnumerable<Slice> slices)
    {
        var sorted = slices.ToList();
        if (sorted.Count == 0)
            throw new AppleToolException("apple-tools: lipo: no input files.");
        var duplicate = sorted.GroupBy(s => (s.CpuType, s.CpuSubtype & 0x00ffffff)).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new AppleToolException($"apple-tools: lipo: more than one input file has the architecture {ArchName(duplicate.First())}.");
        sorted = sorted.OrderBy(s => s.CpuType == CpuTypeArm64 ? 1 : 0).ThenBy(s => s.Align).ToList();

        long offset = 8 + sorted.Count * 20;
        var offsets = new long[sorted.Count];
        for (int i = 0; i < sorted.Count; i++)
        {
            long alignment = 1L << sorted[i].Align;
            offset = (offset + alignment - 1) / alignment * alignment;
            offsets[i] = offset;
            offset += sorted[i].Data.Length;
        }
        if (offset > uint.MaxValue)
            throw new AppleToolException("apple-tools: lipo: the universal file would be larger than 4 GiB.");

        var output = new byte[offset];
        BinaryPrimitives.WriteUInt32BigEndian(output, FatMagic);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4), (uint)sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            var e = output.AsSpan(8 + i * 20, 20);
            BinaryPrimitives.WriteInt32BigEndian(e, sorted[i].CpuType);
            BinaryPrimitives.WriteInt32BigEndian(e[4..], sorted[i].CpuSubtype);
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32BigEndian(e[12..], (uint)sorted[i].Data.Length);
            BinaryPrimitives.WriteUInt32BigEndian(e[16..], (uint)sorted[i].Align);
            sorted[i].Data.CopyTo(output, offsets[i]);
        }
        return output;
    }

    /// <summary>lipo's architecture names.</summary>
    public static string ArchName(Slice s) => (s.CpuType, s.CpuSubtype & 0x00ffffff) switch
    {
        (CpuTypeArm64, 2) => "arm64e",
        (CpuTypeArm64, _) => "arm64",
        (0x01000007, 8) => "x86_64h",
        (0x01000007, _) => "x86_64",
        (7, _) => "i386",
        (12, 9) => "armv7",
        (12, 11) => "armv7s",
        (0x0200000c, _) => "arm64_32",
        var (cpu, sub) => $"(cputype ({cpu}) cpusubtype ({sub}))",
    };

    /// <summary>
    /// <c>lipo -create [-output] &lt;out&gt; &lt;in&gt;...</c> and <c>lipo -info &lt;file&gt;...</c>, the forms the
    /// workload runs, plus <c>-archs</c> and <c>-thin &lt;arch&gt;</c>.
    /// </summary>
    public static int Run(List<string> args, TextWriter stdout)
    {
        string? mode = null, output = null, thinArch = null;
        var inputs = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "-create": mode = "create"; break;
                case "-info": mode = "info"; break;
                case "-archs": mode = "archs"; break;
                case "-thin":
                    mode = "thin";
                    thinArch = i + 1 < args.Count ? args[++i] : throw new AppleToolException("apple-tools: lipo: -thin needs an architecture.");
                    break;
                case "-output" or "-o":
                    output = i + 1 < args.Count ? args[++i] : throw new AppleToolException("apple-tools: lipo: -output needs a file.");
                    break;
                default:
                    if (args[i].StartsWith('-'))
                        throw new AppleToolException($"apple-tools: lipo option '{args[i]}' is not supported.");
                    inputs.Add(args[i]);
                    break;
            }
        }
        if (inputs.Count == 0)
            throw new AppleToolException("apple-tools: lipo: no input files.");

        switch (mode)
        {
            case "create":
                if (output is null)
                    throw new AppleToolException("apple-tools: lipo: -create needs -output.");
                var slices = inputs.SelectMany(p => Slices(File.ReadAllBytes(p))).ToList();
                WriteKeepingMode(output, Create(slices), inputs[0]);
                return 0;
            case "info":
                var text = new StringBuilder();
                var nonFat = new List<string>();
                foreach (var p in inputs)
                {
                    byte[] data = File.ReadAllBytes(p);
                    if (IsFat(data))
                        text.Append($"Architectures in the fat file: {p} are: {string.Join(' ', Slices(data).Select(ArchName))} \n");
                    else
                        nonFat.Add($"Non-fat file: {p} is architecture: {ArchName(ThinSlice(data))}\n");
                }
                stdout.Write(text.ToString() + string.Concat(nonFat));
                return 0;
            case "archs":
                foreach (var p in inputs)
                    stdout.WriteLine(string.Join(' ', Slices(File.ReadAllBytes(p)).Select(ArchName)));
                return 0;
            case "thin":
                if (output is null || inputs.Count != 1)
                    throw new AppleToolException("apple-tools: lipo: -thin needs one input file and -output.");
                var slice = Slices(File.ReadAllBytes(inputs[0])).FirstOrDefault(s => ArchName(s) == thinArch)
                    ?? throw new AppleToolException($"apple-tools: lipo: {inputs[0]} does not contain the architecture {thinArch}.");
                WriteKeepingMode(output, slice.Data, inputs[0]);
                return 0;
            default:
                throw new AppleToolException("apple-tools: lipo: only -create, -info, -archs and -thin are supported.");
        }
    }

    static void WriteKeepingMode(string path, byte[] data, string modeFrom)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir is not null)
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, data);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, File.GetUnixFileMode(modeFrom));
    }
}
