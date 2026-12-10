using System.Buffers.Binary;
using System.Text;

namespace Majorsilence.AppleTools;

/// <summary>
/// Builds a .dSYM bundle for a linked executable, as dsymutil does: reads the debug map the linker
/// left in the executable's symbol table (N_OSO / N_FUN / N_STSYM stabs), takes the DWARF from each
/// object file it names (loose or inside a static library), moves every address to where the linker
/// put that function or variable, and writes the result as an MH_DSYM Mach-O. Covers DWARF 4, which
/// is what Native AOT's compiler and the .NET runtime libraries emit. Unlike Apple's dsymutil it
/// does not deduplicate types or prune debug information for code the linker dropped (that code's
/// addresses become 0), and writes no accelerator tables (lldb indexes the DWARF itself).
/// </summary>
public static class DSym
{
    const uint MhMagic64 = 0xfeedfacf, MhObject = 1, MhDsym = 0xa;
    const uint LcSegment64 = 0x19, LcSymtab = 0x2, LcUuid = 0x1b, LcBuildVersion = 0x32,
        LcVersionMinMacosx = 0x24, LcVersionMinIphoneos = 0x25, LcVersionMinTvos = 0x2f, LcVersionMinWatchos = 0x30;
    const byte NSo = 0x64, NOso = 0x66, NFun = 0x24, NStsym = 0x26, NLcsym = 0x28, NGsym = 0x20;

    /// <summary>Writes <paramref name="dsymDir"/> (X.dSYM) for <paramref name="executable"/>; returns the warnings.</summary>
    public static List<string> Write(string executable, string dsymDir)
    {
        var warnings = new List<string>();
        byte[] exe = File.ReadAllBytes(executable);
        byte[] dwarf = Lipo.IsFat(exe)
            ? Lipo.Create(Lipo.Slices(exe).Select(s => s with { Data = Link(s.Data, warnings) }))
            : Link(exe, warnings);

        string name = Path.GetFileName(executable);
        string contents = Path.Combine(dsymDir, "Contents");
        string dwarfDir = Path.Combine(contents, "Resources", "DWARF");
        Directory.CreateDirectory(dwarfDir);
        File.WriteAllBytes(Path.Combine(dwarfDir, name), dwarf);
        File.WriteAllBytes(Path.Combine(contents, "Info.plist"), InfoPlist(executable, dsymDir));
        return warnings;
    }

    /// <summary>Where the dsymutil stand-in leaves its warnings for the build to report: next to <paramref name="dsymDir"/>, not in it.</summary>
    public static string WarningsFile(string dsymDir) => Path.TrimEndingDirectorySeparator(dsymDir) + ".apple-tools-warnings";

    const string NoDebugMap = "no debug symbols in executable";

    /// <summary>
    /// The warnings to show in a build: every missing object file is one line on stderr, but a build
    /// log gets the first few and a count. An executable with no debug map at all (a prebuilt
    /// framework the app embeds) stays on stderr only, as Apple's dsymutil warning does on a Mac.
    /// </summary>
    public static List<string> SummarizeWarnings(IReadOnlyList<string> warnings, int maxUnopened = 3)
    {
        const string unopened = "unable to open object file: ";
        var result = new List<string>();
        int shown = 0, hidden = 0, countAt = -1;
        foreach (var w in warnings)
        {
            if (w.StartsWith(NoDebugMap, StringComparison.Ordinal))
                continue;
            if (!w.StartsWith(unopened, StringComparison.Ordinal) || shown < maxUnopened)
            {
                result.Add(w);
                if (w.StartsWith(unopened, StringComparison.Ordinal) && ++shown == maxUnopened)
                    countAt = result.Count;
            }
            else
                hidden++;
        }
        if (hidden > 0)
            result.Insert(countAt, $"and {hidden} more object files could not be opened.");
        return result;
    }

    // dsymutil's Info.plist: the identifier and versions of the bundle the executable is in (its
    // Info.plist next to it, or in the folder above for Contents/MacOS), else defaults named after
    // the .dSYM.
    static byte[] InfoPlist(string executable, string dsymDir)
    {
        string id = "com.apple.xcode.dsym." + Path.GetFileNameWithoutExtension(Path.TrimEndingDirectorySeparator(dsymDir));
        string shortVersion = "1.0", version = "1";
        string dir = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        foreach (var candidate in new[] { Path.Combine(dir, "Info.plist"), Path.Combine(dir, "..", "Info.plist") })
        {
            if (!File.Exists(candidate))
                continue;
            try
            {
                var info = Plist.ReadDictionary(File.ReadAllBytes(candidate));
                if (info.GetValueOrDefault("CFBundleIdentifier") is string bundleId)
                    id = "com.apple.xcode.dsym." + bundleId;
                if (info.GetValueOrDefault("CFBundleShortVersionString") is string sv)
                    shortVersion = sv;
                if (info.GetValueOrDefault("CFBundleVersion") is string v)
                    version = v;
            }
            catch (Exception e) when (e is AppleToolException or FormatException or InvalidOperationException)
            {
            }
            break;
        }
        return Plist.WriteXml(new Dictionary<string, object>
        {
            ["CFBundleDevelopmentRegion"] = "English",
            ["CFBundleIdentifier"] = id,
            ["CFBundleInfoDictionaryVersion"] = "6.0",
            ["CFBundlePackageType"] = "dSYM",
            ["CFBundleSignature"] = "????",
            ["CFBundleShortVersionString"] = shortVersion,
            ["CFBundleVersion"] = version,
        });
    }

    // ---------------------------------------------------------------- executable and debug map

    internal sealed record Section(string Segment, string Name, ulong Addr, ulong Size, uint Offset, uint RelOff, uint NReloc);

    internal sealed record Symbol(string Name, byte Type, byte Sect, ulong Value);

    internal sealed class MachO
    {
        public required byte[] Data;
        public uint CpuType, CpuSubtype, FileType;
        public readonly List<(uint Cmd, int Offset, int Size)> Commands = [];
        public readonly List<Section> Sections = [];
        public readonly List<Symbol> Symbols = [];

        public static MachO Parse(byte[] data, string what)
        {
            if (data.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data) != MhMagic64)
                throw new AppleToolException($"apple-tools: {what} is not a 64-bit Mach-O file.");
            var m = new MachO
            {
                Data = data,
                CpuType = U32(data, 4),
                CpuSubtype = U32(data, 8),
                FileType = U32(data, 12),
            };
            uint ncmds = U32(data, 16);
            int off = 32;
            for (uint i = 0; i < ncmds; i++)
            {
                uint cmd = U32(data, off), size = U32(data, off + 4);
                m.Commands.Add((cmd, off, (int)size));
                if (cmd == LcSegment64)
                {
                    uint nsects = U32(data, off + 64);
                    for (int s = 0; s < nsects; s++)
                    {
                        int so = off + 72 + 80 * s;
                        m.Sections.Add(new Section(Str(data, so + 16, 16), Str(data, so, 16), U64(data, so + 32), U64(data, so + 40), U32(data, so + 48), U32(data, so + 56), U32(data, so + 60)));
                    }
                }
                else if (cmd == LcSymtab)
                {
                    int symoff = (int)U32(data, off + 8), nsyms = (int)U32(data, off + 12), stroff = (int)U32(data, off + 16);
                    for (int s = 0; s < nsyms; s++)
                    {
                        int n = symoff + 16 * s;
                        m.Symbols.Add(new Symbol(CString(data, stroff + (int)U32(data, n)), data[n + 4], data[n + 5], U64(data, n + 8)));
                    }
                }
                off += (int)size;
            }
            return m;
        }

        public Section? Find(string segment, string name) => Sections.FirstOrDefault(s => s.Name == name && (s.Segment == segment || s.Segment == ""));

        public byte[] Contents(Section s) => s.Offset == 0 ? new byte[s.Size] : Data.AsSpan((int)s.Offset, (int)s.Size).ToArray();
    }

    sealed class DebugObject
    {
        public required string Path;
        public readonly Dictionary<string, (ulong Address, ulong Size)> Symbols = new(StringComparer.Ordinal);
    }

    static List<DebugObject> DebugMap(MachO exe)
    {
        var globals = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var s in exe.Symbols)
            if ((s.Type & 0xe0) == 0 && (s.Type & 0x0e) == 0x0e && (s.Type & 0x01) != 0)
                globals.TryAdd(s.Name, s.Value);

        var objects = new List<DebugObject>();
        DebugObject? current = null;
        string? function = null;
        ulong functionAddress = 0;
        foreach (var s in exe.Symbols)
        {
            switch (s.Type)
            {
                case NOso:
                    current = new DebugObject { Path = s.Name };
                    objects.Add(current);
                    break;
                case NSo when s.Name.Length == 0:
                    current = null;
                    break;
                case NFun when current is not null:
                    if (s.Name.Length > 0)
                    {
                        function = s.Name;
                        functionAddress = s.Value;
                    }
                    else if (function is not null)
                    {
                        current.Symbols.TryAdd(function, (functionAddress, s.Value));
                        function = null;
                    }
                    break;
                case NStsym or NLcsym when current is not null:
                    current.Symbols.TryAdd(s.Name, (s.Value, 0));
                    break;
                case NGsym when current is not null:
                    if (globals.TryGetValue(s.Name, out var address))
                        current.Symbols.TryAdd(s.Name, (address, 0));
                    break;
            }
        }
        return objects;
    }

    /// <summary>
    /// The file a debug map's N_OSO path names on this host. zig's linker makes each object's path
    /// absolute with POSIX rules on every host (std.fs.path.resolvePosix of the working directory
    /// and the input), so on Windows an absolute input is appended to the working directory:
    /// "C:\work\app/D:\packs\libxamarin.a(runtime.o)". No real Windows path has a drive after a
    /// '/', so the last "/X:\" or "/X:/" starts the path that was meant.
    /// </summary>
    public static string ObjectPath(string debugMapPath, bool windowsHost)
    {
        if (!windowsHost)
            return debugMapPath;
        for (int i = debugMapPath.Length - 3; i > 0; i--)
            if (debugMapPath[i - 1] == '/' && char.IsAsciiLetter(debugMapPath[i]) && debugMapPath[i + 1] == ':' && debugMapPath[i + 2] is '\\' or '/')
                return debugMapPath[i..];
        return debugMapPath;
    }

    // "lib.a(member.o)" -> the member's bytes; a plain path -> the file.
    static byte[]? LoadObject(string path, uint cpuType, Dictionary<string, Dictionary<string, byte[]>> archives)
    {
        path = ObjectPath(path, OperatingSystem.IsWindows());
        if (path.EndsWith(')') && path.LastIndexOf('(') is int open and > 0)
        {
            string archive = path[..open], member = path[(open + 1)..^1];
            if (!archives.TryGetValue(archive, out var members))
            {
                members = File.Exists(archive) ? ArchiveMembers(Thin(File.ReadAllBytes(archive), cpuType)) : [];
                archives[archive] = members;
            }
            return members.GetValueOrDefault(member);
        }
        return File.Exists(path) ? Thin(File.ReadAllBytes(path), cpuType) : null;
    }

    // A universal file's slice for the architecture (static libraries are universal too).
    static byte[] Thin(byte[] data, uint cpuType) =>
        Lipo.IsFat(data) ? (Lipo.Slices(data).FirstOrDefault(s => (uint)s.CpuType == cpuType)?.Data ?? []) : data;

    static Dictionary<string, byte[]> ArchiveMembers(byte[] a)
    {
        var members = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (a.Length < 8 || Encoding.ASCII.GetString(a, 0, 8) != "!<arch>\n")
            return members;
        int off = 8;
        while (off + 60 <= a.Length)
        {
            string name = Encoding.ASCII.GetString(a, off, 16).TrimEnd(' ');
            int size = int.Parse(Encoding.ASCII.GetString(a, off + 48, 10).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            int data = off + 60, length = size;
            if (name.StartsWith("#1/", StringComparison.Ordinal))
            {
                int nameLength = int.Parse(name[3..], System.Globalization.CultureInfo.InvariantCulture);
                name = Encoding.UTF8.GetString(a, data, nameLength).TrimEnd('\0');
                data += nameLength;
                length -= nameLength;
            }
            else if (name.EndsWith('/') && name.Length > 1)
            {
                name = name[..^1];
            }
            if (!name.StartsWith("__.SYMDEF", StringComparison.Ordinal) && name != "/" && name != "//")
                members.TryAdd(name, a.AsSpan(data, length).ToArray());
            off += 60 + size + (size & 1);
        }
        return members;
    }

    // ---------------------------------------------------------------- address mapping

    sealed class AddressMap
    {
        readonly (ulong Obj, ulong Final, ulong Size)[] _symbols;

        public AddressMap(MachO obj, DebugObject debug)
        {
            // Every defined symbol of the object, for the sizes of data symbols (the distance to the
            // next symbol); only the ones in the debug map get an address.
            var defined = obj.Symbols.Where(s => (s.Type & 0xe0) == 0 && (s.Type & 0x0e) == 0x0e).OrderBy(s => s.Value).ToList();
            var list = new List<(ulong, ulong, ulong)>();
            for (int i = 0; i < defined.Count; i++)
            {
                var s = defined[i];
                if (!debug.Symbols.TryGetValue(s.Name, out var final))
                    continue;
                ulong size = final.Size;
                if (size == 0)
                {
                    var section = s.Sect > 0 && s.Sect <= obj.Sections.Count ? obj.Sections[s.Sect - 1] : null;
                    ulong next = defined.Skip(i + 1).FirstOrDefault(n => n.Value > s.Value)?.Value ?? (section is null ? s.Value : section.Addr + section.Size);
                    if (section is not null)
                        next = Math.Min(next, section.Addr + section.Size);
                    size = next > s.Value ? next - s.Value : 0;
                }
                list.Add((s.Value, final.Address, size));
            }
            _symbols = [.. list.OrderBy(s => s.Item1).DistinctBy(s => s.Item1)];
        }

        /// <summary>The index of the symbol an object address is in, or -1.</summary>
        public int SymbolAt(ulong address)
        {
            int lo = 0, hi = _symbols.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (_symbols[mid].Obj <= address) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return found >= 0 && (address < _symbols[found].Obj + _symbols[found].Size || (_symbols[found].Size == 0 && address == _symbols[found].Obj)) ? found : -1;
        }

        /// <summary>A symbol's object address, final address and size.</summary>
        public (ulong Obj, ulong Final, ulong Size) this[int index] => _symbols[index];

        /// <summary>
        /// The final address of an object address, or null when the linker dropped it. An end
        /// address (one past the last byte of a range) belongs to the range that ends there.
        /// </summary>
        public ulong? Map(ulong address, bool end = false)
        {
            int lo = 0, hi = _symbols.Length - 1, found = -1;
            ulong key = end && address > 0 ? address - 1 : address;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (_symbols[mid].Obj <= key) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (found < 0)
                return null;
            var (obj, final, size) = _symbols[found];
            if (end ? address > obj + size : address >= obj + size && !(size == 0 && address == obj))
                return null;
            return final + (address - obj);
        }

        /// <summary>Maps a range: the end through the symbol the start is in, when it lies within it.</summary>
        public (ulong Begin, ulong End)? MapRange(ulong begin, ulong end)
        {
            if (Map(begin) is not ulong b)
                return null;
            if (Map(end, end: true) is ulong e && e >= b && e - b == end - begin)
                return (b, e);
            // The range runs past the end of the symbol it starts in: keep its length.
            return (b, b + (end >= begin ? end - begin : 0));
        }
    }

    // Relocations of one debug section: offset -> the object address (or final address) stored there.
    sealed class Relocations
    {
        public readonly Dictionary<int, (ulong Value, bool Final, int Length)> At = [];

        public Relocations(MachO obj, Section section, Func<string, ulong?> globalAddress)
        {
            for (int i = 0; i < section.NReloc; i++)
            {
                int r = (int)section.RelOff + 8 * i;
                int address = (int)U32(obj.Data, r);
                uint info = U32(obj.Data, r + 4);
                if (address < 0)
                    throw new AppleToolException("apple-tools: scattered relocations in debug information are not supported.");
                int symbolNum = (int)(info & 0xffffff), length = 1 << (int)((info >> 25) & 3), type = (int)(info >> 28);
                bool external = ((info >> 27) & 1) != 0;
                bool subtractor = (obj.CpuType == 0x0100000c && type == 1) || (obj.CpuType == 0x01000007 && type == 5);
                if (subtractor)
                {
                    // SUBTRACTOR then UNSIGNED: target - subtrahend + addend, a length within the
                    // object; stored as is (an offset that moving symbols as a whole keeps right).
                    i++;
                    continue;
                }
                if (type != 0)
                    throw new AppleToolException($"apple-tools: relocation type {type} in debug information is not supported.");
                ulong inPlace = length == 8 ? U64(obj.Data, (int)section.Offset + address) : U32(obj.Data, (int)section.Offset + address);
                if (!external)
                {
                    At[address] = (inPlace, false, length);
                    continue;
                }
                var symbol = obj.Symbols[symbolNum];
                if ((symbol.Type & 0x0e) == 0x0e)
                    At[address] = (symbol.Value + inPlace, false, length);
                else if (globalAddress(symbol.Name) is ulong final)
                    At[address] = (final + inPlace, true, length);
                else
                    At[address] = (0, true, length);
            }
        }
    }

    // ---------------------------------------------------------------- DWARF linking

    sealed class Output
    {
        public readonly MemoryStream Info = new(), Abbrev = new(), Str = new(), Line = new(), Loc = new(), Ranges = new(), Aranges = new();
    }

    static byte[] Link(byte[] exeBytes, List<string> warnings)
    {
        var exe = MachO.Parse(exeBytes, "the executable");
        var globals = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var s in exe.Symbols)
            if ((s.Type & 0xe0) == 0 && (s.Type & 0x0e) == 0x0e)
                globals.TryAdd(s.Name, s.Value);

        var output = new Output();
        var archives = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        var debugMap = DebugMap(exe);
        // Apple's dsymutil says the same of an executable linked without debug information.
        if (debugMap.Count == 0)
            warnings.Add(NoDebugMap + ": its symbol table has no debug map (N_OSO stabs), so the .dSYM has no debug information.");
        int unopened = 0;
        foreach (var debug in debugMap)
        {
            byte[]? bytes = LoadObject(debug.Path, exe.CpuType, archives);
            if (bytes is null)
            {
                warnings.Add($"unable to open object file: {debug.Path}");
                if (++unopened == debugMap.Count)
                    warnings.Add($"none of the {debugMap.Count} object files in the debug map could be opened, so the .dSYM has no debug information.");
                continue;
            }
            MachO obj;
            try
            {
                obj = MachO.Parse(bytes, debug.Path);
            }
            catch (AppleToolException e)
            {
                warnings.Add(e.Message);
                continue;
            }
            if (obj.FileType != MhObject || obj.CpuType != exe.CpuType || obj.Find("__DWARF", "__debug_info") is null)
                continue;
            try
            {
                LinkObject(obj, debug, output, name => globals.TryGetValue(name, out var a) ? a : null);
            }
            catch (AppleToolException e)
            {
                warnings.Add($"{debug.Path}: {e.Message}");
            }
        }
        return WriteDsym(exe, output);
    }

    record struct ListRef(int Offset, ulong CuBaseObj, ulong CuBaseOut, bool Loc);

    static void LinkObject(MachO obj, DebugObject debug, Output output, Func<string, ulong?> globalAddress)
    {
        var map = new AddressMap(obj, debug);
        byte[] Bytes(string name) => obj.Find("__DWARF", name) is { } s ? obj.Contents(s) : [];
        Relocations Relocs(string name) => obj.Find("__DWARF", name) is { } s ? new Relocations(obj, s, globalAddress) : new Relocations(obj, new Section("", "", 0, 0, 0, 0, 0), globalAddress);

        byte[] info = Bytes("__debug_info"), abbrev = Bytes("__debug_abbrev"), str = Bytes("__debug_str"), line = Bytes("__debug_line"),
            loc = Bytes("__debug_loc"), ranges = Bytes("__debug_ranges");
        var infoRelocs = Relocs("__debug_info");
        var lineRelocs = Relocs("__debug_line");
        var locRelocs = Relocs("__debug_loc");
        var rangesRelocs = Relocs("__debug_ranges");

        uint infoBase = (uint)output.Info.Length, abbrevBase = (uint)output.Abbrev.Length, strBase = (uint)output.Str.Length,
            locBase = (uint)output.Loc.Length, rangesBase = (uint)output.Ranges.Length;

        ulong MapAddress(ulong value, bool end = false) => map.Map(value, end) ?? 0;

        // Values in .debug_info: relocated (object address or already final) or plain object addresses.
        ulong ObjectValue(Relocations relocs, byte[] section, int at, int length, out bool final)
        {
            if (relocs.At.TryGetValue(at, out var r))
            {
                final = r.Final;
                return r.Value;
            }
            final = false;
            return length == 8 ? U64(section, at) : U32(section, at);
        }

        var lists = new List<ListRef>();
        var lineOffsets = new Dictionary<int, uint>();
        var handled = new HashSet<int>();
        var arangeUnits = new List<(uint InfoOffset, List<(ulong, ulong)> Ranges)>();

        int unit = 0;
        while (unit + 11 <= info.Length)
        {
            uint unitLength = U32(info, unit);
            if (unitLength >= 0xfffffff0)
                throw new AppleToolException("64-bit DWARF is not supported.");
            ushort version = U16(info, unit + 4);
            int end = unit + 4 + (int)unitLength;
            if (version is < 2 or > 4)
                throw new AppleToolException($"DWARF version {version} is not supported (2 to 4 are).");
            uint abbrevOffset = U32(info, unit + 6);
            byte addrSize = info[unit + 10];
            W32(info, unit + 6, abbrevOffset + abbrevBase);
            var abbrevs = ParseAbbrevs(abbrev, (int)abbrevOffset);
            var unitRanges = new List<(ulong, ulong)>();
            arangeUnits.Add(((uint)(infoBase + unit), unitRanges));
            var functions = new List<(ulong Low, ulong High)>();
            var stmtLists = new List<(int At, uint Value)>();

            ulong cuBaseObj = 0, cuBaseOut = 0;
            int depth = 0;
            int pos = unit + 11;
            bool first = true;
            while (pos < end)
            {
                ulong code = ULeb(info, ref pos);
                if (code == 0)
                {
                    depth--;
                    continue;
                }
                var a = abbrevs[code];
                var attrs = new List<(ulong Name, ulong Form, int Pos, int Size)>();
                foreach (var (name, formIn) in a.Attributes)
                {
                    ulong form = formIn;
                    if (form == 0x16) // indirect
                        form = ULeb(info, ref pos);
                    int start = pos;
                    SkipForm(info, ref pos, form, addrSize, version);
                    attrs.Add((name, form, start, pos - start));
                }

                // low_pc / high_pc of this DIE.
                var low = attrs.FirstOrDefault(x => x.Name == 0x11);
                var high = attrs.FirstOrDefault(x => x.Name == 0x12);
                bool hasRanges = attrs.Any(x => x.Name == 0x55);
                ulong lowObj = 0;
                bool lowFinal = false;
                if (low.Size == 8 && low.Form == 0x01)
                    lowObj = ObjectValue(infoRelocs, info, low.Pos, 8, out lowFinal);

                if (first)
                {
                    // The unit's base address: location and range lists are relative to it. The
                    // output base is the mapped low_pc of a unit with one contiguous range, else 0.
                    cuBaseObj = lowObj;
                    cuBaseOut = high.Size > 0 && !hasRanges ? (lowFinal ? lowObj : MapAddress(lowObj)) : 0;
                    if (low.Size == 8 && low.Form == 0x01)
                    {
                        W64(info, low.Pos, cuBaseOut);
                        handled.Add(low.Pos);
                    }
                }
                else if (low.Size == 8 && low.Form == 0x01)
                {
                    ulong lowOut = lowFinal ? lowObj : MapAddress(lowObj);
                    W64(info, low.Pos, lowOut);
                    handled.Add(low.Pos);
                    if (high.Size > 0)
                    {
                        ulong length;
                        if (high.Form == 0x01)
                        {
                            ulong highObj = ObjectValue(infoRelocs, info, high.Pos, 8, out bool highFinal);
                            ulong highOut = lowOut == 0 ? 0 : highFinal ? highObj : lowOut + (highObj - lowObj);
                            W64(info, high.Pos, highOut);
                            handled.Add(high.Pos);
                            length = highObj - lowObj;
                        }
                        else
                        {
                            length = ReadUnsigned(info, high.Pos, high.Form);
                        }
                        if (a.Tag == 0x2e && lowOut != 0 && length > 0)
                            unitRanges.Add((lowOut, length));
                        if (a.Tag == 0x2e && !lowFinal && length > 0)
                            functions.Add((lowObj, lowObj + length));
                    }
                }

                foreach (var (name, form, at, size) in attrs)
                {
                    switch (form)
                    {
                        case 0x0e: // strp
                            W32(info, at, U32(info, at) + strBase);
                            break;
                        case 0x10 when version >= 3: // ref_addr (offset size)
                            W32(info, at, U32(info, at) + infoBase);
                            break;
                        case 0x17: // sec_offset
                        case 0x06 when version < 4 && (name is 0x10 or 0x55 || IsListAttribute(name)): // data4 as a section offset (DWARF 2/3)
                            uint value = U32(info, at);
                            if (name == 0x10) // stmt_list: rewritten once the unit's functions are known
                            {
                                stmtLists.Add((at, value));
                            }
                            else if (name == 0x55) // ranges
                            {
                                lists.Add(new ListRef((int)value, cuBaseObj, cuBaseOut, Loc: false));
                                W32(info, at, value + rangesBase);
                            }
                            else if (IsListAttribute(name))
                            {
                                lists.Add(new ListRef((int)value, cuBaseObj, cuBaseOut, Loc: true));
                                W32(info, at, value + locBase);
                            }
                            break;
                    }
                }

                first = false;
                if (a.HasChildren)
                    depth++;
            }

            functions.Sort();
            foreach (var (at, value) in stmtLists)
            {
                if (!lineOffsets.TryGetValue((int)value, out uint outLine))
                {
                    outLine = (uint)output.Line.Length;
                    RewriteLineTable(line, (int)value, lineRelocs, map, functions, output.Line);
                    lineOffsets[(int)value] = outLine;
                }
                W32(info, at, outLine);
            }
            unit = end;
        }

        // Every other relocated address in .debug_info (DW_OP_addr in location expressions).
        foreach (var (at, r) in infoRelocs.At)
        {
            if (handled.Contains(at) || r.Length != 8)
                continue;
            W64(info, at, r.Final ? r.Value : MapAddress(r.Value));
        }

        // Location and range lists, rewritten in place relative to the unit's output base.
        var listDone = new HashSet<(bool, int)>();
        foreach (var l in lists)
        {
            if (!listDone.Add((l.Loc, l.Offset)))
                continue;
            byte[] section = l.Loc ? loc : ranges;
            var relocs = l.Loc ? locRelocs : rangesRelocs;
            int p = l.Offset;
            ulong baseObj = l.CuBaseObj, baseOut = l.CuBaseOut;
            while (p + 16 <= section.Length)
            {
                bool rb = relocs.At.TryGetValue(p, out var relBegin), re = relocs.At.TryGetValue(p + 8, out var relEnd);
                ulong rawBegin = U64(section, p), rawEnd = U64(section, p + 8);
                if (!rb && !re && rawBegin == 0 && rawEnd == 0)
                    break;
                if (!rb && rawBegin == ulong.MaxValue)
                {
                    // Base address selection: a new base for the entries that follow.
                    baseObj = re ? relEnd.Value : rawEnd;
                    baseOut = re && relEnd.Final ? relEnd.Value : MapAddress(baseObj);
                    W64(section, p + 8, baseOut);
                    p += 16;
                    continue;
                }
                ulong begin = rb ? relBegin.Value : baseObj + rawBegin;
                ulong endAddr = re ? relEnd.Value : baseObj + rawEnd;
                var mapped = map.MapRange(begin, endAddr);
                if (mapped is (ulong b, ulong e) && b >= baseOut)
                {
                    W64(section, p, b - baseOut);
                    W64(section, p + 8, e - baseOut);
                }
                else
                {
                    // Dropped code: an empty range that is neither a terminator nor a base selection.
                    W64(section, p, 1);
                    W64(section, p + 8, 1);
                }
                p += 16;
                if (l.Loc)
                {
                    int exprLength = U16(section, p);
                    int exprStart = p + 2;
                    // DW_OP_addr operands in the expression.
                    foreach (var (at, r) in relocs.At)
                        if (at >= exprStart && at + 8 <= exprStart + exprLength && r.Length == 8)
                            W64(section, at, r.Final ? r.Value : MapAddress(r.Value));
                    p = exprStart + exprLength;
                }
            }
        }

        output.Info.Write(info);
        output.Abbrev.Write(abbrev);
        output.Str.Write(str);
        output.Loc.Write(loc);
        output.Ranges.Write(ranges);
        foreach (var (infoOffset, unitRanges) in arangeUnits)
            WriteAranges(output.Aranges, infoOffset, unitRanges);
    }

    // Attributes whose section offset points into .debug_loc.
    static bool IsListAttribute(ulong name) => name is 0x02 or 0x0c or 0x19 or 0x1a or 0x2a or 0x2e or 0x38 or 0x40 or 0x48 or 0x4a or 0x4d;

    sealed record Abbrev(ulong Tag, bool HasChildren, List<(ulong Name, ulong Form)> Attributes);

    static Dictionary<ulong, Abbrev> ParseAbbrevs(byte[] data, int offset)
    {
        var result = new Dictionary<ulong, Abbrev>();
        int p = offset;
        while (p < data.Length)
        {
            ulong code = ULeb(data, ref p);
            if (code == 0)
                break;
            ulong tag = ULeb(data, ref p);
            bool children = data[p++] != 0;
            var attrs = new List<(ulong, ulong)>();
            while (true)
            {
                ulong name = ULeb(data, ref p), form = ULeb(data, ref p);
                if (name == 0 && form == 0)
                    break;
                attrs.Add((name, form));
            }
            result[code] = new Abbrev(tag, children, attrs);
        }
        return result;
    }

    static void SkipForm(byte[] d, ref int p, ulong form, int addrSize, int version)
    {
        switch (form)
        {
            case 0x01: p += addrSize; break;                       // addr
            case 0x0b or 0x11 or 0x0c: p += 1; break;              // data1, ref1, flag
            case 0x05 or 0x12: p += 2; break;                      // data2, ref2
            case 0x06 or 0x13 or 0x0e or 0x17: p += 4; break;      // data4, ref4, strp, sec_offset
            case 0x07 or 0x14 or 0x20: p += 8; break;              // data8, ref8, ref_sig8
            case 0x10: p += version <= 2 ? addrSize : 4; break;    // ref_addr
            case 0x0d or 0x0f or 0x15: ULeb(d, ref p); break;      // sdata, udata, ref_udata
            case 0x19: break;                                      // flag_present
            case 0x08: while (d[p++] != 0) { } break;              // string
            case 0x0a: p += 1 + d[p]; break;                       // block1
            case 0x03: p += 2 + U16(d, p); break;                  // block2
            case 0x04: p += 4 + (int)U32(d, p); break;             // block4
            case 0x09 or 0x18: { int n = (int)ULeb(d, ref p); p += n; break; } // block, exprloc
            default: throw new AppleToolException($"DWARF form 0x{form:x} is not supported.");
        }
    }

    static ulong ReadUnsigned(byte[] d, int p, ulong form) => form switch
    {
        0x0b => d[p],
        0x05 => U16(d, p),
        0x06 => U32(d, p),
        0x07 => U64(d, p),
        0x0f => ULebAt(d, p),
        _ => 0,
    };

    // .debug_aranges for one unit: its functions' final ranges, merged where they touch.
    static void WriteAranges(MemoryStream o, uint infoOffset, List<(ulong Start, ulong Length)> ranges)
    {
        if (ranges.Count == 0)
            return;
        var merged = new List<(ulong Start, ulong End)>();
        foreach (var (start, length) in ranges.OrderBy(r => r.Start))
        {
            if (merged.Count > 0 && merged[^1].End >= start)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, start + length));
            else
                merged.Add((start, start + length));
        }
        var b = new List<byte>();
        b.AddRange(LE16(2));
        b.AddRange(LE32(infoOffset));
        b.Add(8);
        b.Add(0);
        b.AddRange(new byte[4]); // pad the 12-byte header to 16
        foreach (var (start, end) in merged)
        {
            b.AddRange(LE64(start));
            b.AddRange(LE64(end - start));
        }
        b.AddRange(new byte[16]);
        o.Write(LE32((uint)b.Count));
        o.Write(b.ToArray());
    }

    // ---------------------------------------------------------------- line tables

    sealed class Row
    {
        public ulong Address;
        public ulong File = 1, Line = 1, Column, Isa, Discriminator;
        public bool IsStmt, BasicBlock, EndSequence, PrologueEnd, EpilogueBegin;
        public Row Clone() => (Row)MemberwiseClone();
    }

    /// <summary>
    /// Copies the line table at <paramref name="offset"/> to <paramref name="o"/> with its rows
    /// moved to their final addresses: one sequence per run of rows the linker kept together, and
    /// none for rows of code it dropped.
    /// </summary>
    static void RewriteLineTable(byte[] d, int offset, Relocations relocs, AddressMap map, List<(ulong Low, ulong High)> functions, MemoryStream o)
    {
        uint unitLength = U32(d, offset);
        int end = offset + 4 + (int)unitLength;
        ushort version = U16(d, offset + 4);
        uint headerLength = U32(d, offset + 6);
        int programStart = offset + 10 + (int)headerLength;
        int h = offset + 10;
        byte minInst = d[h++];
        if (version >= 4)
            h++; // maximum_operations_per_instruction
        bool defaultIsStmt = d[h++] != 0;
        sbyte lineBase = (sbyte)d[h++];
        byte lineRange = d[h++];
        byte opcodeBase = d[h++];
        var stdLengths = d.AsSpan(h, opcodeBase - 1).ToArray();

        // Run the program into rows.
        var rows = new List<Row>();
        var state = new Row { IsStmt = defaultIsStmt };
        int p = programStart;
        while (p < end)
        {
            byte op = d[p++];
            if (op >= opcodeBase)
            {
                int adj = op - opcodeBase;
                state.Address += (ulong)(adj / lineRange * minInst);
                state.Line = (ulong)((long)state.Line + lineBase + adj % lineRange);
                rows.Add(state.Clone());
                state.BasicBlock = state.PrologueEnd = state.EpilogueBegin = false;
                state.Discriminator = 0;
                continue;
            }
            switch (op)
            {
                case 0:
                {
                    int len = (int)ULeb(d, ref p);
                    int next = p + len;
                    byte ext = d[p++];
                    if (ext == 1)
                    {
                        state.EndSequence = true;
                        rows.Add(state.Clone());
                        state = new Row { IsStmt = defaultIsStmt };
                    }
                    else if (ext == 2)
                    {
                        state.Address = relocs.At.TryGetValue(p, out var r) ? r.Value : U64(d, p);
                    }
                    else if (ext == 4)
                    {
                        state.Discriminator = ULeb(d, ref p);
                    }
                    p = next;
                    break;
                }
                case 1:
                    rows.Add(state.Clone());
                    state.BasicBlock = state.PrologueEnd = state.EpilogueBegin = false;
                    state.Discriminator = 0;
                    break;
                case 2: state.Address += ULeb(d, ref p) * minInst; break;
                case 3: state.Line = (ulong)((long)state.Line + SLeb(d, ref p)); break;
                case 4: state.File = ULeb(d, ref p); break;
                case 5: state.Column = ULeb(d, ref p); break;
                case 6: state.IsStmt = !state.IsStmt; break;
                case 7: state.BasicBlock = true; break;
                case 8: state.Address += (ulong)((255 - opcodeBase) / lineRange * minInst); break;
                case 9: state.Address += U16(d, p); p += 2; break;
                case 10: state.PrologueEnd = true; break;
                case 11: state.EpilogueBegin = true; break;
                case 12: state.Isa = ULeb(d, ref p); break;
                default:
                    for (int i = 0; i < stdLengths[op - 1]; i++)
                        ULeb(d, ref p);
                    break;
            }
        }

        // Group rows into runs that stay together in the output, and emit each as a sequence.
        var program = new List<byte>();
        int seqStart = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (!rows[i].EndSequence)
                continue;
            EmitSequence(rows.GetRange(seqStart, i - seqStart + 1), map, functions, program, minInst, defaultIsStmt);
            seqStart = i + 1;
        }

        var header = d.AsSpan(offset + 4, programStart - offset - 4).ToArray();
        o.Write(LE32((uint)(header.Length + program.Count)));
        o.Write(header);
        o.Write(program.ToArray());
    }

    static void EmitSequence(List<Row> rows, AddressMap map, List<(ulong Low, ulong High)> functions, List<byte> program, byte minInst, bool defaultIsStmt)
    {
        // A run is the rows of one symbol (function) the linker kept, in address order; it ends
        // at the next row or at the end of the symbol, whichever is first - as dsymutil does.
        var symbols = rows.Select(r => r.EndSequence ? -1 : map.SymbolAt(r.Address)).ToList();
        int i = 0;
        while (i < rows.Count - 1)
        {
            int sym = symbols[i];
            if (sym < 0)
            {
                i++;
                continue;
            }
            var (obj, final, size) = map[sym];
            ulong delta = final - obj;
            int j = i + 1;
            while (j < rows.Count - 1 && symbols[j] == sym && rows[j].Address >= rows[j - 1].Address)
                j++;
            // The end of the function (DW_TAG_subprogram) the run starts in, when the DWARF says;
            // the linker's symbol size can include alignment padding.
            ulong symbolEnd = obj + size;
            int f = LastAtOrBefore(functions, rows[i].Address);
            if (f >= 0 && rows[i].Address < functions[f].High)
                symbolEnd = Math.Min(symbolEnd, functions[f].High);
            ulong endObj = Math.Min(rows[j].Address >= rows[j - 1].Address ? rows[j].Address : symbolEnd, symbolEnd);
            if (endObj <= rows[j - 1].Address)
                endObj = Math.Min(rows[j - 1].Address + minInst, Math.Max(symbolEnd, rows[j - 1].Address + minInst));
            Emit(rows.GetRange(i, j - i), delta, endObj + delta, program, minInst, defaultIsStmt);
            i = j;
        }
    }

    static int LastAtOrBefore(List<(ulong Low, ulong High)> sorted, ulong address)
    {
        int lo = 0, hi = sorted.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid].Low <= address) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }

    static void Emit(List<Row> run, ulong delta, ulong endFinal, List<byte> o, byte minInst, bool defaultIsStmt)
    {
        var s = new Row { IsStmt = defaultIsStmt };
        o.Add(0); o.Add(9); o.Add(2);
        ulong address = run[0].Address + delta;
        o.AddRange(LE64(address));
        foreach (var r in run)
        {
            ulong target = r.Address + delta;
            if (r.File != s.File) { o.Add(4); o.AddRange(ULebBytes(r.File)); s.File = r.File; }
            if (r.Column != s.Column) { o.Add(5); o.AddRange(ULebBytes(r.Column)); s.Column = r.Column; }
            if (r.IsStmt != s.IsStmt) { o.Add(6); s.IsStmt = r.IsStmt; }
            if (r.Line != s.Line) { o.Add(3); o.AddRange(SLebBytes((long)r.Line - (long)s.Line)); s.Line = r.Line; }
            if (target != address) { o.Add(2); o.AddRange(ULebBytes((target - address) / minInst)); address = target; }
            if (r.BasicBlock) o.Add(7);
            if (r.PrologueEnd) o.Add(10);
            if (r.EpilogueBegin) o.Add(11);
            if (r.Isa != s.Isa) { o.Add(12); o.AddRange(ULebBytes(r.Isa)); s.Isa = r.Isa; }
            if (r.Discriminator != 0)
            {
                var v = ULebBytes(r.Discriminator);
                o.Add(0); o.AddRange(ULebBytes((ulong)v.Length + 1)); o.Add(4); o.AddRange(v);
            }
            o.Add(1);
        }
        if (endFinal > address)
        {
            o.Add(2);
            o.AddRange(ULebBytes((endFinal - address) / minInst));
        }
        o.Add(0); o.Add(1); o.Add(1);
    }

    // ---------------------------------------------------------------- the MH_DSYM file

    static byte[] WriteDsym(MachO exe, Output dwarf)
    {
        var cmds = new List<byte[]>();
        foreach (var (cmd, off, size) in exe.Commands)
            if (cmd is LcUuid or LcBuildVersion or LcVersionMinMacosx or LcVersionMinIphoneos or LcVersionMinTvos or LcVersionMinWatchos)
                cmds.Add(exe.Data.AsSpan(off, size).ToArray());

        // The executable's symbols without the debug map, and their strings.
        var symbols = exe.Symbols.Where(s => (s.Type & 0xe0) == 0).ToList();
        var strings = new MemoryStream();
        strings.WriteByte(0);
        var nlist = new MemoryStream();
        foreach (var s in symbols)
        {
            uint strx = (uint)strings.Length;
            strings.Write(Encoding.UTF8.GetBytes(s.Name));
            strings.WriteByte(0);
            nlist.Write(LE32(strx));
            nlist.WriteByte(s.Type);
            nlist.WriteByte(s.Sect);
            nlist.Write(LE16(0));
            nlist.Write(LE64(s.Value));
        }
        while (strings.Length % 8 != 0)
            strings.WriteByte(0);

        // Segments of the executable (no contents), then __LINKEDIT and __DWARF.
        var segments = exe.Commands.Where(c => c.Cmd == LcSegment64).ToList();
        string SegName(int off) => Str(exe.Data, off + 8, 16);
        var dwarfSections = new (string Name, MemoryStream Data)[]
        {
            ("__debug_line", dwarf.Line), ("__debug_aranges", dwarf.Aranges), ("__debug_info", dwarf.Info),
            ("__debug_abbrev", dwarf.Abbrev), ("__debug_str", dwarf.Str), ("__debug_loc", dwarf.Loc), ("__debug_ranges", dwarf.Ranges),
        }.Where(s => s.Data.Length > 0).ToArray();

        int segCmdsSize = segments.Where(s => SegName(s.Offset) != "__LINKEDIT").Sum(s => s.Size) + 72 /* __LINKEDIT */ + 72 + 80 * dwarfSections.Length;
        int headerSize = 32 + cmds.Sum(c => c.Length) + 24 /* LC_SYMTAB */ + segCmdsSize;
        long symoff = Align(headerSize, 0x1000);
        long stroff = symoff + nlist.Length;
        long linkeditEnd = stroff + strings.Length;
        long dwarfOff = Align(linkeditEnd, 0x1000);

        ulong linkeditVm = 0, maxVm = 0;
        foreach (var (_, off, _) in segments)
        {
            ulong vmaddr = U64(exe.Data, off + 24), vmsize = U64(exe.Data, off + 32);
            if (SegName(off) == "__LINKEDIT")
                linkeditVm = vmaddr;
            maxVm = Math.Max(maxVm, vmaddr + vmsize);
        }
        if (linkeditVm == 0)
            linkeditVm = maxVm;
        ulong linkeditVmSize = (ulong)Align(linkeditEnd - symoff, 0x1000);
        ulong dwarfVm = Math.Max(maxVm, linkeditVm + linkeditVmSize);

        var load = new MemoryStream();
        foreach (var c in cmds)
            load.Write(c);
        load.Write(LE32(LcSymtab)); load.Write(LE32(24));
        load.Write(LE32((uint)symoff)); load.Write(LE32((uint)symbols.Count));
        load.Write(LE32((uint)stroff)); load.Write(LE32((uint)strings.Length));
        int ncmds = cmds.Count + 1;
        foreach (var (_, off, size) in segments)
        {
            if (SegName(off) == "__LINKEDIT")
                continue;
            var seg = exe.Data.AsSpan(off, size).ToArray();
            W64(seg, 40, 0); W64(seg, 48, 0); // fileoff, filesize
            uint nsects = U32(seg, 64);
            for (int s = 0; s < nsects; s++)
            {
                int so = 72 + 80 * s;
                W32(seg, so + 48, 0); W32(seg, so + 56, 0); W32(seg, so + 60, 0); // offset, reloff, nreloc
            }
            load.Write(seg);
            ncmds++;
        }
        load.Write(Segment("__LINKEDIT", linkeditVm, linkeditVmSize, (ulong)symoff, (ulong)(linkeditEnd - symoff), 0));
        ncmds++;

        ulong dwarfSize = 0;
        foreach (var (_, data) in dwarfSections)
            dwarfSize += (ulong)data.Length;
        load.Write(Segment("__DWARF", dwarfVm, (ulong)Align((long)dwarfSize, 0x1000), (ulong)dwarfOff, dwarfSize, (uint)dwarfSections.Length));
        ulong sectOff = 0;
        foreach (var (name, data) in dwarfSections)
        {
            var sect = new byte[80];
            Encoding.ASCII.GetBytes(name).CopyTo(sect, 0);
            Encoding.ASCII.GetBytes("__DWARF").CopyTo(sect, 16);
            W64(sect, 32, dwarfVm + sectOff);
            W64(sect, 40, (ulong)data.Length);
            W32(sect, 48, (uint)(dwarfOff + (long)sectOff));
            load.Write(sect);
            sectOff += (ulong)data.Length;
        }
        ncmds++;

        var file = new MemoryStream();
        file.Write(LE32(MhMagic64)); file.Write(LE32(exe.CpuType)); file.Write(LE32(exe.CpuSubtype)); file.Write(LE32(MhDsym));
        file.Write(LE32((uint)ncmds)); file.Write(LE32((uint)load.Length)); file.Write(LE32(0)); file.Write(LE32(0));
        file.Write(load.ToArray());
        file.SetLength(symoff);
        file.Position = symoff;
        file.Write(nlist.ToArray());
        file.Write(strings.ToArray());
        file.SetLength(dwarfOff);
        file.Position = dwarfOff;
        foreach (var (_, data) in dwarfSections)
            file.Write(data.ToArray());
        return file.ToArray();
    }

    static byte[] Segment(string name, ulong vmaddr, ulong vmsize, ulong fileoff, ulong filesize, uint nsects)
    {
        var seg = new byte[72];
        W32(seg, 0, LcSegment64);
        W32(seg, 4, 72 + 80 * nsects);
        Encoding.ASCII.GetBytes(name).CopyTo(seg, 8);
        W64(seg, 24, vmaddr); W64(seg, 32, vmsize); W64(seg, 40, fileoff); W64(seg, 48, filesize);
        W32(seg, 56, name == "__LINKEDIT" ? 1u : 7u); W32(seg, 60, name == "__LINKEDIT" ? 1u : 3u);
        W32(seg, 64, nsects);
        return seg;
    }

    // ---------------------------------------------------------------- helpers

    static long Align(long v, long a) => (v + a - 1) / a * a;
    static ushort U16(byte[] d, int p) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p));
    static uint U32(byte[] d, int p) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p));
    static ulong U64(byte[] d, int p) => BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p));
    static void W32(byte[] d, int p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(p), v);
    static void W64(byte[] d, int p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(p), v);
    static byte[] LE16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    static byte[] LE32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    static byte[] LE64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); return b; }
    static string Str(byte[] d, int p, int n) => Encoding.ASCII.GetString(d, p, n).TrimEnd('\0');

    static string CString(byte[] d, int p)
    {
        int e = Array.IndexOf(d, (byte)0, p);
        return Encoding.UTF8.GetString(d, p, (e < 0 ? d.Length : e) - p);
    }

    static ulong ULeb(byte[] d, ref int p)
    {
        ulong v = 0;
        int shift = 0;
        while (true)
        {
            byte b = d[p++];
            v |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0)
                return v;
            shift += 7;
        }
    }

    static ulong ULebAt(byte[] d, int p) => ULeb(d, ref p);

    static long SLeb(byte[] d, ref int p)
    {
        long v = 0;
        int shift = 0;
        byte b;
        do
        {
            b = d[p++];
            v |= (long)(b & 0x7f) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0)
            v |= -1L << shift;
        return v;
    }

    static byte[] ULebBytes(ulong v)
    {
        var o = new List<byte>();
        do
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            if (v != 0)
                b |= 0x80;
            o.Add(b);
        } while (v != 0);
        return [.. o];
    }

    static byte[] SLebBytes(long v)
    {
        var o = new List<byte>();
        while (true)
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            bool done = (v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0);
            if (!done)
                b |= 0x80;
            o.Add(b);
            if (done)
                return [.. o];
        }
    }
}
