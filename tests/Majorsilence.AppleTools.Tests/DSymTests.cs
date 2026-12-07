using System.Buffers.Binary;
using System.Text;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// The dsymutil stand-in, on a hand-built object file and an executable whose debug map puts the
// object's two functions in the opposite order (as a linker may). Checked end to end on the Mac
// against Apple's dsymutil: atos and lldb give the same function, file, line and variables.
public class DSymTests
{
    const ulong TextBase = 0x100004000;

    sealed record Sect(string Segment, string Name, ulong Addr, byte[] Data, List<(int Offset, uint Info)>? Relocs = null);

    // f at object 0x00..0x10, g at 0x10..0x20; the linker puts g at TextBase and f at TextBase + 0x100.
    static (byte[] Object, int[] LowPcOffsets) Object()
    {
        // .debug_abbrev: 1 = compile unit (name strp, stmt_list, low_pc), 2 = subprogram (name, low_pc, high_pc data4).
        byte[] abbrev = [1, 0x11, 1, 0x03, 0x0e, 0x10, 0x17, 0x11, 0x01, 0, 0, 2, 0x2e, 0, 0x03, 0x0e, 0x11, 0x01, 0x12, 0x06, 0, 0, 0];
        byte[] str = Encoding.ASCII.GetBytes("a.cs\0f\0g\0");

        var info = new List<byte>();
        info.AddRange(new byte[4]); // unit_length, below
        info.AddRange(LE16(4)); info.AddRange(LE32(0)); info.Add(8);
        var lowPcs = new List<int>();
        info.Add(1); info.AddRange(LE32(0)); info.AddRange(LE32(0)); lowPcs.Add(info.Count); info.AddRange(LE64(0));
        info.Add(2); info.AddRange(LE32(5)); lowPcs.Add(info.Count); info.AddRange(LE64(0x00)); info.AddRange(LE32(0x10));
        info.Add(2); info.AddRange(LE32(7)); lowPcs.Add(info.Count); info.AddRange(LE64(0x10)); info.AddRange(LE32(0x10));
        info.Add(0);
        BinaryPrimitives.WriteUInt32LittleEndian(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(info), (uint)(info.Count - 4));

        // .debug_line (v4): rows at 0 (line 10), 8 (11), 0x10 (20), 0x18 (21), end at 0x20.
        var header = new List<byte> { 1, 1, 1, unchecked((byte)-5), 14, 13, 0, 1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 1, 0 };
        header.AddRange(Encoding.ASCII.GetBytes("a.cs\0")); header.AddRange(new byte[] { 0, 0, 0, 0 });
        var program = new List<byte> { 0, 9, 2 };
        int setAddress = program.Count;
        program.AddRange(LE64(0));
        program.AddRange(new byte[] { 3, 9, 1, 2, 8, 3, 1, 1, 2, 8, 3, 9, 1, 2, 8, 3, 1, 1, 2, 8, 0, 1, 1 });
        var line = new List<byte>();
        line.AddRange(LE32((uint)(2 + 4 + header.Count + program.Count)));
        line.AddRange(LE16(4));
        line.AddRange(LE32((uint)header.Count));
        line.AddRange(header);
        int programStart = line.Count;
        line.AddRange(program);

        // Section-relative (non-external) 8-byte relocations against __text (section 1).
        uint Reloc8 = 1u | (3u << 25);
        var sections = new List<Sect>
        {
            new("__TEXT", "__text", 0, new byte[0x20]),
            new("__DWARF", "__debug_info", 0x20, [.. info], lowPcs.Select(o => (o, Reloc8)).ToList()),
            new("__DWARF", "__debug_abbrev", 0x20 + (ulong)info.Count, abbrev),
            new("__DWARF", "__debug_str", 0x20 + (ulong)(info.Count + abbrev.Length), str),
            new("__DWARF", "__debug_line", 0x20 + (ulong)(info.Count + abbrev.Length + str.Length), [.. line], [(programStart + setAddress, Reloc8)]),
        };
        var symbols = new List<(string, byte, byte, ulong)> { ("_f", 0x0e, 1, 0x00), ("_g", 0x0e, 1, 0x10) };
        return (MachO(1, sections, symbols, []), [.. lowPcs]);
    }

    static byte[] Executable(string objectPath)
    {
        byte[] uuid = [0x01, 0x23, 0x45, 0x67, 0x89, 0xab, 0xcd, 0xef, 0x01, 0x23, 0x45, 0x67, 0x89, 0xab, 0xcd, 0xef];
        var lcUuid = new List<byte>();
        lcUuid.AddRange(LE32(0x1b)); lcUuid.AddRange(LE32(24)); lcUuid.AddRange(uuid);
        var symbols = new List<(string, byte, byte, ulong)>
        {
            ("/src/", 0x64, 0, 0), ("a.cs", 0x64, 0, 0), (objectPath, 0x66, 0, 0),
            ("", 0x2e, 1, TextBase + 0x100), ("_f", 0x24, 1, TextBase + 0x100), ("", 0x24, 0, 0x10), ("", 0x4e, 1, 0x10),
            ("", 0x2e, 1, TextBase), ("_g", 0x24, 1, TextBase), ("", 0x24, 0, 0x10), ("", 0x4e, 1, 0x10),
            ("", 0x64, 1, 0),
            ("_f", 0x0e, 1, TextBase + 0x100), ("_g", 0x0e, 1, TextBase),
        };
        return MachO(2, [new("__TEXT", "__text", TextBase, new byte[0x200])], symbols, [[.. lcUuid]]);
    }

    [Test]
    public async Task MovesEachFunctionsDebugInformationToWhereTheLinkerPutIt()
    {
        string dir = Directory.CreateTempSubdirectory("dsym-").FullName;
        var (obj, lowPcs) = Object();
        File.WriteAllBytes(Path.Combine(dir, "a.o"), obj);
        File.WriteAllBytes(Path.Combine(dir, "App"), Executable(Path.Combine(dir, "a.o")));

        var warnings = DSym.Write(Path.Combine(dir, "App"), Path.Combine(dir, "App.dSYM"));

        await Assert.That(warnings).IsEmpty();
        byte[] dwarf = File.ReadAllBytes(Path.Combine(dir, "App.dSYM", "Contents", "Resources", "DWARF", "App"));
        await Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(dwarf.AsSpan(12))).IsEqualTo(0xau); // MH_DSYM
        await Assert.That(Section(dwarf, "__TEXT", "__text").Offset).IsEqualTo(0u);

        byte[] info = Contents(dwarf, "__debug_info");
        await Assert.That(U64(info, lowPcs[0])).IsEqualTo(0UL);                // the unit's base
        await Assert.That(U64(info, lowPcs[1])).IsEqualTo(TextBase + 0x100);   // f
        await Assert.That(U64(info, lowPcs[2])).IsEqualTo(TextBase);           // g

        var rows = LineRows(Contents(dwarf, "__debug_line"));
        await Assert.That(rows).IsEquivalentTo(new (ulong, long, bool)[]
        {
            (TextBase + 0x100, 10, false), (TextBase + 0x108, 11, false), (TextBase + 0x110, 11, true),
            (TextBase, 20, false), (TextBase + 0x08, 21, false), (TextBase + 0x10, 21, true),
        });

        // .debug_aranges: g then f, each 0x10 long.
        byte[] aranges = Contents(dwarf, "__debug_aranges");
        await Assert.That(U64(aranges, 16)).IsEqualTo(TextBase);
        await Assert.That(U64(aranges, 32)).IsEqualTo(TextBase + 0x100);

        var plist = Plist.ReadDictionary(File.ReadAllBytes(Path.Combine(dir, "App.dSYM", "Contents", "Info.plist")));
        await Assert.That(plist["CFBundleIdentifier"]).IsEqualTo("com.apple.xcode.dsym.App");
    }

    [Test]
    public async Task ReadsObjectsInsideStaticLibraries()
    {
        string dir = Directory.CreateTempSubdirectory("dsym-ar-").FullName;
        var (obj, lowPcs) = Object();
        // A BSD archive: a symbol table member, then the object under a long (#1/) name.
        var ar = new List<byte>(Encoding.ASCII.GetBytes("!<arch>\n"));
        void Member(string header, byte[] data)
        {
            ar.AddRange(Encoding.ASCII.GetBytes(header));
            ar.AddRange(data);
            if (ar.Count % 2 == 1)
                ar.Add((byte)'\n');
        }
        Member($"{"__.SYMDEF SORTED",-16}{"0",-12}{"0",-6}{"0",-6}{"644",-8}{8,-10}`\n", new byte[8]);
        string name = "a_long_member_name.o";
        byte[] padded = [.. Encoding.ASCII.GetBytes(name), .. new byte[24 - name.Length]];
        Member($"{"#1/24",-16}{"0",-12}{"0",-6}{"0",-6}{"644",-8}{padded.Length + obj.Length,-10}`\n", [.. padded, .. obj]);
        File.WriteAllBytes(Path.Combine(dir, "liba.a"), [.. ar]);
        File.WriteAllBytes(Path.Combine(dir, "App"), Executable(Path.Combine(dir, "liba.a") + "(" + name + ")"));

        var warnings = DSym.Write(Path.Combine(dir, "App"), Path.Combine(dir, "App.dSYM"));

        await Assert.That(warnings).IsEmpty();
        byte[] info = Contents(File.ReadAllBytes(Path.Combine(dir, "App.dSYM", "Contents", "Resources", "DWARF", "App")), "__debug_info");
        await Assert.That(U64(info, lowPcs[1])).IsEqualTo(TextBase + 0x100);
    }

    [Test]
    public async Task WarnsAboutMissingObjects()
    {
        string dir = Directory.CreateTempSubdirectory("dsym-missing-").FullName;
        File.WriteAllBytes(Path.Combine(dir, "App"), Executable(Path.Combine(dir, "gone.o")));

        var warnings = DSym.Write(Path.Combine(dir, "App"), Path.Combine(dir, "App.dSYM"));

        await Assert.That(warnings[0]).Contains("gone.o");
        await Assert.That(warnings[1]).Contains("none of the 1 object files");
        await Assert.That(warnings.Count).IsEqualTo(2);
        await Assert.That(File.Exists(Path.Combine(dir, "App.dSYM", "Contents", "Resources", "DWARF", "App"))).IsTrue();
    }

    [Test]
    public async Task WarnsAboutAnExecutableWithNoDebugMap()
    {
        string dir = Directory.CreateTempSubdirectory("dsym-nomap-").FullName;
        File.WriteAllBytes(Path.Combine(dir, "App"), MachO(2, [new("__TEXT", "__text", TextBase, new byte[0x20])], [("_f", 0x0f, 1, TextBase)], []));

        var warnings = DSym.Write(Path.Combine(dir, "App"), Path.Combine(dir, "App.dSYM"));

        await Assert.That(warnings.Single()).StartsWith("no debug symbols in executable");
        await Assert.That(DSym.SummarizeWarnings(warnings)).IsEmpty();
    }

    // zig's linker joins the working directory and each input with POSIX rules on every host,
    // so on Windows an absolute input ends up after the working directory.
    [Test]
    [Arguments(@"C:\work\app/D:\a\obj\IBTest.o", @"D:\a\obj\IBTest.o")]
    [Arguments(@"C:\work\app/D:\packs\libxamarin.a(runtime.o)", @"D:\packs\libxamarin.a(runtime.o)")]
    [Arguments(@"C:\work\app/D:/a/obj/IBTest.o", "D:/a/obj/IBTest.o")]
    [Arguments(@"C:\work\app/C:\root/obj\x.o", @"C:\root/obj\x.o")]
    [Arguments(@"C:\work\app/obj\Release\x.o", @"C:\work\app/obj\Release\x.o")]
    [Arguments(@"D:\a\obj\IBTest.o", @"D:\a\obj\IBTest.o")]
    public async Task RecoversWindowsObjectPathsFromZigsDebugMap(string debugMapPath, string expected)
    {
        await Assert.That(DSym.ObjectPath(debugMapPath, windowsHost: true)).IsEqualTo(expected);
        await Assert.That(DSym.ObjectPath(debugMapPath, windowsHost: false)).IsEqualTo(debugMapPath);
    }

    [Test]
    [RunOn(TUnit.Core.Enums.OS.Windows)]
    public async Task ReadsObjectsWhoseWindowsPathZigAppendedToTheWorkingDirectory()
    {
        string dir = Directory.CreateTempSubdirectory("dsym-win-").FullName;
        var (obj, lowPcs) = Object();
        File.WriteAllBytes(Path.Combine(dir, "a.o"), obj);
        File.WriteAllBytes(Path.Combine(dir, "App"), Executable(Environment.CurrentDirectory + "/" + Path.Combine(dir, "a.o")));

        var warnings = DSym.Write(Path.Combine(dir, "App"), Path.Combine(dir, "App.dSYM"));

        await Assert.That(warnings).IsEmpty();
        byte[] info = Contents(File.ReadAllBytes(Path.Combine(dir, "App.dSYM", "Contents", "Resources", "DWARF", "App")), "__debug_info");
        await Assert.That(U64(info, lowPcs[1])).IsEqualTo(TextBase + 0x100);
    }

    [Test]
    public async Task SummarizesMissingObjectsForTheBuildLog()
    {
        var warnings = Enumerable.Range(0, 5).Select(i => $"unable to open object file: /o/{i}.o").Append("none of the 5 object files in the debug map could be opened").ToList();

        var summary = DSym.SummarizeWarnings(warnings);

        await Assert.That(string.Join("\n", summary)).IsEqualTo(string.Join("\n",
            "unable to open object file: /o/0.o", "unable to open object file: /o/1.o", "unable to open object file: /o/2.o",
            "and 2 more object files could not be opened.",
            "none of the 5 object files in the debug map could be opened"));
    }

    // ------------------------------------------------------------------ Mach-O helpers

    static byte[] MachO(uint fileType, List<Sect> sections, List<(string Name, byte Type, byte Sect, ulong Value)> symbols, List<byte[]> extraCommands)
    {
        var bySegment = sections.GroupBy(s => s.Segment).ToList();
        int cmdsSize = extraCommands.Sum(c => c.Length) + 24 + bySegment.Sum(g => 72 + 80 * g.Count());
        int dataStart = 32 + cmdsSize;
        var data = new List<byte>();
        var offsets = new Dictionary<Sect, int>();
        foreach (var s in sections)
        {
            offsets[s] = dataStart + data.Count;
            data.AddRange(s.Data);
            while (data.Count % 8 != 0)
                data.Add(0);
        }
        var relocOffsets = new Dictionary<Sect, int>();
        foreach (var s in sections.Where(s => s.Relocs is { Count: > 0 }))
        {
            relocOffsets[s] = dataStart + data.Count;
            foreach (var (offset, rinfo) in s.Relocs!)
            {
                data.AddRange(LE32((uint)offset));
                data.AddRange(LE32(rinfo));
            }
        }
        int symoff = dataStart + data.Count;
        var strings = new List<byte> { 0 };
        foreach (var (name, type, sect, value) in symbols)
        {
            data.AddRange(LE32((uint)strings.Count));
            strings.AddRange(Encoding.UTF8.GetBytes(name)); strings.Add(0);
            data.Add(type); data.Add(sect); data.AddRange(LE16(0)); data.AddRange(LE64(value));
        }
        int stroff = dataStart + data.Count;
        data.AddRange(strings);

        var o = new List<byte>();
        o.AddRange(LE32(0xfeedfacf)); o.AddRange(LE32(0x0100000c)); o.AddRange(LE32(0)); o.AddRange(LE32(fileType));
        o.AddRange(LE32((uint)(extraCommands.Count + 1 + bySegment.Count))); o.AddRange(LE32((uint)cmdsSize)); o.AddRange(LE32(0)); o.AddRange(LE32(0));
        foreach (var c in extraCommands)
            o.AddRange(c);
        o.AddRange(LE32(0x2)); o.AddRange(LE32(24)); o.AddRange(LE32((uint)symoff)); o.AddRange(LE32((uint)symbols.Count)); o.AddRange(LE32((uint)stroff)); o.AddRange(LE32((uint)strings.Count));
        foreach (var g in bySegment)
        {
            var list = g.ToList();
            ulong vmaddr = list.Min(s => s.Addr), vmend = list.Max(s => s.Addr + (ulong)s.Data.Length);
            o.AddRange(LE32(0x19)); o.AddRange(LE32((uint)(72 + 80 * list.Count)));
            o.AddRange(Name16(fileType == 1 ? "" : g.Key));
            o.AddRange(LE64(vmaddr)); o.AddRange(LE64(vmend - vmaddr)); o.AddRange(LE64((ulong)offsets[list[0]])); o.AddRange(LE64(vmend - vmaddr));
            o.AddRange(LE32(7)); o.AddRange(LE32(7)); o.AddRange(LE32((uint)list.Count)); o.AddRange(LE32(0));
            foreach (var s in list)
            {
                o.AddRange(Name16(s.Name)); o.AddRange(Name16(s.Segment));
                o.AddRange(LE64(s.Addr)); o.AddRange(LE64((ulong)s.Data.Length));
                o.AddRange(LE32((uint)offsets[s])); o.AddRange(LE32(0));
                o.AddRange(LE32(relocOffsets.TryGetValue(s, out int r) ? (uint)r : 0)); o.AddRange(LE32((uint)(s.Relocs?.Count ?? 0)));
                o.AddRange(LE32(0)); o.AddRange(LE32(0)); o.AddRange(LE32(0)); o.AddRange(LE32(0));
            }
        }
        o.AddRange(data);
        return [.. o];
    }

    static (uint Offset, ulong Size) Section(byte[] m, string segment, string name)
    {
        uint ncmds = BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(16));
        int off = 32;
        for (int i = 0; i < ncmds; i++)
        {
            uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(off)), size = BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(off + 4));
            if (cmd == 0x19)
            {
                uint nsects = BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(off + 64));
                for (int s = 0; s < nsects; s++)
                {
                    int so = off + 72 + 80 * s;
                    if (Encoding.ASCII.GetString(m, so, 16).TrimEnd('\0') == name && Encoding.ASCII.GetString(m, so + 16, 16).TrimEnd('\0') == segment)
                        return (BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(so + 48)), BinaryPrimitives.ReadUInt64LittleEndian(m.AsSpan(so + 40)));
                }
            }
            off += (int)size;
        }
        throw new InvalidOperationException($"no section {segment},{name}");
    }

    static byte[] Contents(byte[] m, string name)
    {
        var (offset, size) = Section(m, "__DWARF", name);
        return m.AsSpan((int)offset, (int)size).ToArray();
    }

    // The rows of a line table written by DSym (standard opcodes only): address, line, end_sequence.
    static List<(ulong, long, bool)> LineRows(byte[] d)
    {
        var rows = new List<(ulong, long, bool)>();
        int headerLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(6));
        int end = 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(d);
        int p = 10 + headerLength;
        ulong address = 0;
        long line = 1;
        while (p < end)
        {
            byte op = d[p++];
            switch (op)
            {
                case 0:
                    int len = d[p++];
                    byte ext = d[p];
                    if (ext == 1) { rows.Add((address, line, true)); address = 0; line = 1; }
                    else if (ext == 2) address = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p + 1));
                    p += len;
                    break;
                case 1: rows.Add((address, line, false)); break;
                case 2: address += Leb(d, ref p); break;
                case 3: line += (long)Leb(d, ref p); break;
                case 4 or 5: Leb(d, ref p); break;
                case 6: break;
                default: throw new InvalidOperationException($"unexpected line opcode {op}");
            }
        }
        return rows;
    }

    static ulong Leb(byte[] d, ref int p)
    {
        ulong v = 0;
        int shift = 0;
        byte b;
        do { b = d[p++]; v |= (ulong)(b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
        return v;
    }

    static ulong U64(byte[] d, int p) => BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p));
    static byte[] Name16(string s) { var b = new byte[16]; Encoding.ASCII.GetBytes(s).CopyTo(b, 0); return b; }
    static byte[] LE16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    static byte[] LE32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    static byte[] LE64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); return b; }
}
