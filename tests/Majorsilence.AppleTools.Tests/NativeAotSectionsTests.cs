using System.Buffers.Binary;
using System.Text;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// What zig's linker does differently from ld64 to a Native AOT app, and the repairs: the managed
// code ranges the bootstrapper registers (after the link) and the EH table zig would leave out
// (before it). Hand-built Mach-O files laid out as zig 0.17 leaves them; IBTest's "runtime gc"
// check covers the real thing on a simulator.
public class NativeAotSectionsTests
{
    const uint CpuArm64 = 0x0100000c, CpuX86_64 = 0x01000007;

    sealed record Sect(string Segment, string Name, ulong Addr, ulong Size, uint Flags, byte[]? Data = null, (int Address, int Symbol, int Type, bool PcRel, int Length)[]? Relocs = null);

    sealed record Sym(string Name, byte Type, byte Sect, ulong Value);

    // header, one LC_SEGMENT_64 with every section, LC_SYMTAB; then section data (at file offset =
    // address for executables, packed for objects), relocations, symbols, strings.
    static byte[] MachO(uint fileType, uint cpu, IReadOnlyList<Sect> sections, IReadOnlyList<Sym> symbols)
    {
        int headerSize = 32 + 72 + 80 * sections.Count + 24;
        var dataOffsets = new int[sections.Count];
        int end = headerSize;
        for (int i = 0; i < sections.Count; i++)
        {
            if (sections[i].Data is null)
                continue;
            dataOffsets[i] = fileType == 2 ? (int)sections[i].Addr : (end + 7) & ~7;
            end = Math.Max(end, dataOffsets[i] + sections[i].Data!.Length);
        }
        var relocOffsets = new int[sections.Count];
        for (int i = 0; i < sections.Count; i++)
        {
            relocOffsets[i] = end;
            end += 8 * (sections[i].Relocs?.Length ?? 0);
        }
        int symoff = (end + 7) & ~7, stroff = symoff + 16 * symbols.Count;
        var strings = new List<byte> { 0x20, 0 };
        var strx = new List<uint>();
        foreach (var s in symbols)
        {
            strx.Add((uint)strings.Count);
            strings.AddRange(Encoding.ASCII.GetBytes(s.Name));
            strings.Add(0);
        }
        var d = new byte[stroff + strings.Count];
        void W32(int p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(p), v);
        void W64(int p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(p), v);
        void Name(int p, string n) => Encoding.ASCII.GetBytes(n).CopyTo(d, p);

        W32(0, 0xfeedfacf); W32(4, cpu); W32(12, fileType); W32(16, 2); W32(20, (uint)(headerSize - 32));
        int seg = 32;
        W32(seg, 0x19); W32(seg + 4, (uint)(72 + 80 * sections.Count));
        if (fileType == 2)
            Name(seg + 8, "__TEXT");
        W32(seg + 64, (uint)sections.Count);
        for (int i = 0; i < sections.Count; i++)
        {
            int so = seg + 72 + 80 * i;
            var s = sections[i];
            Name(so, s.Name); Name(so + 16, s.Segment);
            W64(so + 32, s.Addr); W64(so + 40, s.Size);
            W32(so + 48, (uint)dataOffsets[i]);
            W32(so + 56, (uint)relocOffsets[i]); W32(so + 60, (uint)(s.Relocs?.Length ?? 0));
            W32(so + 64, s.Flags);
            s.Data?.CopyTo(d, dataOffsets[i]);
            for (int r = 0; r < (s.Relocs?.Length ?? 0); r++)
            {
                var (address, symbol, type, pcrel, length) = s.Relocs![r];
                W32(relocOffsets[i] + 8 * r, (uint)address);
                W32(relocOffsets[i] + 8 * r + 4, (uint)symbol | (pcrel ? 1u << 24 : 0) | ((uint)length << 25) | (1u << 27) | ((uint)type << 28));
            }
        }
        int st = seg + 72 + 80 * sections.Count;
        W32(st, 0x2); W32(st + 4, 24); W32(st + 8, (uint)symoff); W32(st + 12, (uint)symbols.Count); W32(st + 16, (uint)stroff); W32(st + 20, (uint)strings.Count);
        for (int i = 0; i < symbols.Count; i++)
        {
            int n = symoff + 16 * i;
            W32(n, strx[i]); d[n + 4] = symbols[i].Type; d[n + 5] = symbols[i].Sect; W64(n + 8, symbols[i].Value);
        }
        strings.ToArray().CopyTo(d, stroff);
        return d;
    }

    static uint Insn(byte[] d, ulong at) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)at));

    // The executable zig makes: the bootstrapper's function at 0x1000 (adrp + ldr from the GOT for
    // each of the four code-section symbols), the ILCompiler object's __managedcode (0x40 bytes,
    // two methods) at 0x1040 and its __unbox (0x10) at 0x1080, all in __text; __managedcode and
    // __unbox are empty sections after it, where the section$ symbols point.
    static (byte[] Exe, byte[] Ilc, byte[] Boot) Arm64Link(ulong managedAt = 0x1040)
    {
        var text = new byte[0x100];
        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(text.AsSpan(8 * i), 0x90000001u + (uint)i);     // adrp x1+i, GOT@PAGE
            BinaryPrimitives.WriteUInt32LittleEndian(text.AsSpan(8 * i + 4), 0xf9400021u + (uint)(i * 0x21)); // ldr x1+i, [x1+i, GOT@PAGEOFF]
        }
        var exe = MachO(2, CpuArm64,
        [
            new("__TEXT", "__text", 0x1000, 0x100, 0x80000400, text),
            new("__TEXT", "__managedcode", 0x1100, 0, 0x80000400),
            new("__TEXT", "__unbox", 0x1100, 0, 0x80000400),
        ],
        [
            new("__ZL17InitializeRuntimev", 0x0e, 1, 0x1000),
            new("_Method_A", 0x0e, 1, managedAt),
            new("_Method_B", 0x0e, 1, 0x1060),
            new("_Unbox_A", 0x0e, 1, 0x1080),
            new("section$start$__TEXT$__managedcode", 0x0e, 2, 0x1100),
            new("section$end$__TEXT$__managedcode", 0x0e, 2, 0x1100),
            new("section$start$__TEXT$__unbox", 0x0e, 3, 0x1100),
            new("section$end$__TEXT$__unbox", 0x0e, 3, 0x1100),
        ]);
        var ilc = MachO(1, CpuArm64,
        [
            new("__TEXT", "__managedcode", 0, 0x40, 0x80000400, new byte[0x40]),
            new("__TEXT", "__unbox", 0x40, 0x10, 0x80000400, new byte[0x10]),
        ],
        [
            new("_Method_A", 0x1e, 1, 0),
            new("_Method_B", 0x1e, 1, 0x20),
            new("_Unbox_A", 0x1e, 2, 0x40),
        ]);
        // GOT_LOAD_PAGE21 (5) on each adrp, GOT_LOAD_PAGEOFF12 (6) on each ldr.
        var relocs = Enumerable.Range(0, 4).SelectMany(i => new[] { (8 * i, 1 + i, 5, true, 2), (8 * i + 4, 1 + i, 6, false, 2) }).ToArray();
        var boot = MachO(1, CpuArm64,
        [
            new("__TEXT", "__text", 0, 0x20, 0x80000400, new byte[0x20], relocs),
        ],
        [
            new("__ZL17InitializeRuntimev", 0x0e, 1, 0),
            new("section$start$__TEXT$__managedcode", 0x01, 0, 0),
            new("section$end$__TEXT$__managedcode", 0x01, 0, 0),
            new("section$start$__TEXT$__unbox", 0x01, 0, 0),
            new("section$end$__TEXT$__unbox", 0x01, 0, 0),
        ]);
        return (exe, ilc, boot);
    }

    static (string Exe, string Ilc, string Boot) Write(string dir, (byte[] Exe, byte[] Ilc, byte[] Boot) link)
    {
        string exe = Path.Combine(dir, "App"), ilc = Path.Combine(dir, "App.o"), boot = Path.Combine(dir, "libbootstrapperdll.o");
        File.WriteAllBytes(exe, link.Exe);
        File.WriteAllBytes(ilc, link.Ilc);
        File.WriteAllBytes(boot, link.Boot);
        return (exe, ilc, boot);
    }

    [Test]
    public async Task PointsTheBootstrapperAtWhereZigPutTheManagedCode()
    {
        var dir = Directory.CreateTempSubdirectory("native-aot-sections-");
        try
        {
            var (exe, ilc, boot) = Write(dir.FullName, Arm64Link());
            var done = NativeAotSections.Fix(exe, [ilc, boot]);
            await Assert.That(done.Count).IsEqualTo(3);

            byte[] d = File.ReadAllBytes(exe);
            // The function is at file offset 0x1000 (address = file offset in the test executable).
            // managedcode start 0x1040 / end 0x1080, unbox start 0x1080 / end 0x1090: page 1 from page 1.
            ulong[] targets = [0x1040, 0x1080, 0x1080, 0x1090];
            for (int i = 0; i < 4; i++)
            {
                uint rd = 1 + (uint)i;
                await Assert.That(Insn(d, 0x1000 + 8 * (ulong)i)).IsEqualTo(0x90000000u | rd);                                    // adrp xN, page delta 0
                await Assert.That(Insn(d, 0x1000 + 8 * (ulong)i + 4)).IsEqualTo(0x91000000u | ((uint)(targets[i] & 0xfff) << 10) | (rd << 5) | rd); // add xN, xN, #pageoff
            }
            var symbols = Symbols(d);
            await Assert.That(symbols["section$start$__TEXT$__managedcode"]).IsEqualTo(0x1040UL);
            await Assert.That(symbols["section$end$__TEXT$__managedcode"]).IsEqualTo(0x1080UL);
            await Assert.That(symbols["section$start$__TEXT$__unbox"]).IsEqualTo(0x1080UL);
            await Assert.That(symbols["section$end$__TEXT$__unbox"]).IsEqualTo(0x1090UL);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RefusesWhenTheManagedCodeWasNotKeptInOnePiece()
    {
        var dir = Directory.CreateTempSubdirectory("native-aot-sections-");
        try
        {
            // _Method_A 0x10 further on than _Method_B says the section starts.
            var (exe, ilc, boot) = Write(dir.FullName, Arm64Link(managedAt: 0x1050));
            await Assert.That(() => NativeAotSections.Fix(exe, [ilc, boot])).Throws<AppleToolException>();
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task LeavesALinkThatKeptTheSectionsAlone()
    {
        var dir = Directory.CreateTempSubdirectory("native-aot-sections-");
        try
        {
            var exe = Path.Combine(dir.FullName, "App");
            var bytes = MachO(2, CpuArm64,
                [new("__TEXT", "__text", 0x1000, 0x10, 0x80000400, new byte[0x10]), new("__TEXT", "__managedcode", 0x1010, 0x30, 0x80000400, new byte[0x30])],
                [new("section$start$__TEXT$__managedcode", 0x0e, 2, 0x1010)]);
            File.WriteAllBytes(exe, bytes);
            await Assert.That(NativeAotSections.Fix(exe, []).Count).IsEqualTo(0);
            await Assert.That(File.ReadAllBytes(exe)).IsEquivalentTo(bytes);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RelaxesX86_64GotLoadsToLea()
    {
        var dir = Directory.CreateTempSubdirectory("native-aot-sections-");
        try
        {
            // movq start@GOTPCREL(%rip), %rsi at 0x1000: 48 8b 35 <disp32> (X86_64_RELOC_GOT_LOAD), and
            // movl end@GOTPCREL(%rip), %r8d at 0x1010: 44 8b 05 <disp32> (X86_64_RELOC_GOT), the 32-bit
            // length the iossimulator-x64 bootstrapper computes.
            var text = new byte[0x100];
            text[0] = 0x48; text[1] = 0x8b; text[2] = 0x35;
            text[0x10] = 0x44; text[0x11] = 0x8b; text[0x12] = 0x05;
            string exe = Path.Combine(dir.FullName, "App"), ilc = Path.Combine(dir.FullName, "App.o"), boot = Path.Combine(dir.FullName, "boot.o");
            File.WriteAllBytes(exe, MachO(2, CpuX86_64,
                [new("__TEXT", "__text", 0x1000, 0x100, 0x80000400, text), new("__TEXT", "__managedcode", 0x1100, 0, 0x80000400)],
                [new("_boot", 0x0e, 1, 0x1000), new("_M", 0x0e, 1, 0x1040), new("section$start$__TEXT$__managedcode", 0x0e, 2, 0x1100), new("section$end$__TEXT$__managedcode", 0x0e, 2, 0x1100)]));
            File.WriteAllBytes(ilc, MachO(1, CpuX86_64, [new("__TEXT", "__managedcode", 0, 0x20, 0x80000400, new byte[0x20])], [new("_M", 0x1e, 1, 0)]));
            File.WriteAllBytes(boot, MachO(1, CpuX86_64,
                [new("__TEXT", "__text", 0, 0x20, 0x80000400, new byte[0x20], [(3, 1, 3, true, 2), (0x13, 2, 4, true, 2)])],
                [new("_boot", 0x0e, 1, 0), new("section$start$__TEXT$__managedcode", 0x01, 0, 0), new("section$end$__TEXT$__managedcode", 0x01, 0, 0)]));
            NativeAotSections.Fix(exe, [ilc, boot]);
            byte[] d = File.ReadAllBytes(exe);
            await Assert.That(d[0x1001]).IsEqualTo((byte)0x8d);
            await Assert.That(BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(0x1003))).IsEqualTo(0x1040 - 0x1007);
            await Assert.That(d[0x1010]).IsEqualTo((byte)0x44);
            await Assert.That(d[0x1011]).IsEqualTo((byte)0x8d);
            await Assert.That(BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(0x1013))).IsEqualTo(0x1060 - 0x1017);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task CopiesAnObjectWithoutTheDebugAttributeOnItsEhTable()
    {
        var dir = Directory.CreateTempSubdirectory("native-aot-sections-");
        try
        {
            string obj = Path.Combine(dir.FullName, "App.o");
            var original = MachO(1, CpuArm64,
            [
                new("__DATA", ".dotnet_eh_table", 0, 8, 0x02000000, new byte[8]),
                new("__DWARF", "__debug_info", 8, 8, 0x02000000, new byte[8]),
            ], []);
            File.WriteAllBytes(obj, original);
            string? copy = NativeAotSections.LinkableCopy(obj);
            await Assert.That(copy).IsEqualTo(Path.Combine(dir.FullName, "App.apple-tools.o"));
            byte[] d = File.ReadAllBytes(copy!);
            const int firstSection = 32 + 72;
            await Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(firstSection + 64))).IsEqualTo(0u);
            await Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(firstSection + 80 + 64))).IsEqualTo(0x02000000u);
            await Assert.That(File.ReadAllBytes(obj)).IsEquivalentTo(original);

            // What clang writes: DWARF, and the compact unwind entries the linker makes the unwind table from.
            string plain = Path.Combine(dir.FullName, "main.o");
            File.WriteAllBytes(plain, MachO(1, CpuArm64, [new("__DWARF", "__debug_info", 0, 8, 0x02000000, new byte[8]), new("__LD", "__compact_unwind", 8, 32, 0x02000000, new byte[32])], []));
            await Assert.That(NativeAotSections.LinkableCopy(plain)).IsNull();
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    static Dictionary<string, ulong> Symbols(byte[] d)
    {
        int symtab = 32 + (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(32 + 4));
        int symoff = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(symtab + 8)), nsyms = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(symtab + 12));
        int stroff = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(symtab + 16));
        var result = new Dictionary<string, ulong>();
        for (int i = 0; i < nsyms; i++)
        {
            int n = symoff + 16 * i, s = stroff + (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(n));
            int e = Array.IndexOf(d, (byte)0, s);
            result[Encoding.ASCII.GetString(d, s, e - s)] = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(n + 8));
        }
        return result;
    }
}
