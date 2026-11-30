using System.Buffers.Binary;
using System.Text;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// The strip stand-in (strip -s list -i, as the workload runs it after dsymutil), on a hand-built
// executable. Checked on the Mac against Apple's strip: the IBTest Mac Catalyst app and its
// extension, an iOS device app and a universal simulator app come out byte for byte the same.
public class StripTests
{
    // Symbols of the test executable, in table order.
    static readonly (string Name, byte Type, ushort Desc)[] Symbols =
    [
        ("a.cs", 0x64, 0),                   // 0 debug map: dropped
        ("_local", 0x0e, 0),                 // 1 local: dropped
        ("_pext_used", 0x1e, 0),             // 2 private extern used by the stubs: kept
        ("_pext_listed", 0x1e, 0),           // 3 private extern in the list: kept
        ("__mh_execute_header", 0x0f, 0x10), // 4 referenced dynamically: kept
        ("_keep", 0x0f, 0),                  // 5 in the list: kept
        ("_drop", 0x0f, 0),                  // 6 not in the list: dropped
        ("_zundef", 0x01, 0),                // 7 undefined: kept (sorted by name)
        ("_aundef", 0x01, 0),                // 8 undefined: kept
    ];

    const int StubsHeader = 32 + 72 + 80; // the __stubs section header (second in __TEXT)

    static byte[] Executable()
    {
        // __LINKEDIT: export trie, symbol table, indirect table (2 entries + 4 bytes padding), strings.
        byte[] trie = ExportTrie.Build(
        [
            new("__mh_execute_header", 0, 0, 0, null),
            new("_drop", 0, 0x1010, 0, null),
            new("_keep", 0, 0x1000, 0, null),
        ]);
        var strings = new List<byte> { 0x20, 0 };
        var strx = new List<uint>();
        foreach (var s in Symbols)
        {
            strx.Add((uint)strings.Count);
            strings.AddRange(Encoding.ASCII.GetBytes(s.Name));
            strings.Add(0);
        }
        while (strings.Count % 8 != 0)
            strings.Add(0);

        const int ncmds = 6;
        int cmdsSize = (72 + 80 * 2) + 72 + 16 + 24 + 80;
        int linkedit = (32 + cmdsSize + 0xfff) & ~0xfff;
        int trieOff = linkedit, symoff = trieOff + trie.Length, indirectOff = symoff + 16 * Symbols.Length, stroff = indirectOff + 8 + 4;
        int end = stroff + strings.Count;

        var o = new byte[end];
        void W32(int p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(o.AsSpan(p), v);
        void W64(int p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(o.AsSpan(p), v);
        void Name(int p, string s) => Encoding.ASCII.GetBytes(s).CopyTo(o, p);
        W32(0, 0xfeedfacf); W32(4, 0x0100000c); W32(12, 2); W32(16, ncmds); W32(20, (uint)cmdsSize); W32(24, 0x4);
        int c = 32;
        // __TEXT: __text, then __stubs (two 12-byte stubs, indirect entries from 0).
        W32(c, 0x19); W32(c + 4, 72 + 160); Name(c + 8, "__TEXT"); W64(c + 24, 0x100000000); W64(c + 32, 0x4000); W32(c + 64, 2);
        Name(c + 72, "__text"); Name(c + 88, "__TEXT"); W64(c + 104, 0x100001000); W64(c + 112, 0x20);
        Name(c + 152, "__stubs"); Name(c + 168, "__TEXT"); W64(c + 184, 0x100001020); W64(c + 192, 24);
        W32(c + 152 + 64, 0x80000408); W32(c + 152 + 68, 0); W32(c + 152 + 72, 12);
        c += 72 + 160;
        W32(c, 0x19); W32(c + 4, 72); Name(c + 8, "__LINKEDIT"); W64(c + 24, 0x100004000); W64(c + 32, 0x4000); W64(c + 40, (ulong)linkedit); W64(c + 48, (ulong)(end - linkedit));
        c += 72;
        W32(c, 0x80000033); W32(c + 4, 16); W32(c + 8, (uint)trieOff); W32(c + 12, (uint)trie.Length);
        c += 16;
        W32(c, 0x2); W32(c + 4, 24); W32(c + 8, (uint)symoff); W32(c + 12, (uint)Symbols.Length); W32(c + 16, (uint)stroff); W32(c + 20, (uint)strings.Count);
        c += 24;
        W32(c, 0xb); W32(c + 4, 80); W32(c + 12, 4); W32(c + 16, 4); W32(c + 20, 3); W32(c + 24, 7); W32(c + 28, 2);
        W32(c + 56, (uint)indirectOff); W32(c + 60, 2);

        trie.CopyTo(o, trieOff);
        for (int i = 0; i < Symbols.Length; i++)
        {
            int n = symoff + 16 * i;
            W32(n, strx[i]);
            o[n + 4] = Symbols[i].Type;
            o[n + 5] = (byte)((Symbols[i].Type & 0x0e) == 0x0e ? 1 : 0);
            BinaryPrimitives.WriteUInt16LittleEndian(o.AsSpan(n + 6), Symbols[i].Desc);
            W64(n + 8, (Symbols[i].Type & 0x0e) == 0x0e ? 0x100001000UL + (ulong)i : 0);
        }
        W32(indirectOff, 8);     // stub 0: _aundef
        W32(indirectOff + 4, 2); // stub 1: _pext_used
        strings.ToArray().CopyTo(o, stroff);
        return o;
    }

    static uint U32(byte[] d, int p) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p));

    static int Command(byte[] d, uint cmd)
    {
        int off = 32;
        for (int i = 0; i < U32(d, 16); i++)
        {
            if (U32(d, off) == cmd)
                return off;
            off += (int)U32(d, off + 4);
        }
        throw new InvalidOperationException($"no load command 0x{cmd:x}");
    }

    [Test]
    public async Task KeepsWhatAppleStripKeepsInItsOrder()
    {
        byte[] stripped = Strip.StripThin(Executable(), ["_keep", "_pext_listed", "_not_there"], ignoreMissing: true);

        int symtab = Command(stripped, 0x2), dysymtab = Command(stripped, 0xb);
        int symoff = (int)U32(stripped, symtab + 8), nsyms = (int)U32(stripped, symtab + 12), stroff = (int)U32(stripped, symtab + 16);
        string NameAt(int i)
        {
            int p = stroff + (int)U32(stripped, symoff + 16 * i);
            return Encoding.ASCII.GetString(stripped, p, Array.IndexOf(stripped, (byte)0, p) - p);
        }
        // Locals (private externs), then definitions, then undefined symbols sorted by name.
        await Assert.That(Enumerable.Range(0, nsyms).Select(NameAt).ToArray())
            .IsEquivalentTo(new[] { "_pext_used", "_pext_listed", "__mh_execute_header", "_keep", "_aundef", "_zundef" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // dysymtab: 2 locals, 2 definitions from index 2, 2 undefined from index 4.
        await Assert.That(new[] { U32(stripped, dysymtab + 12), U32(stripped, dysymtab + 16), U32(stripped, dysymtab + 20), U32(stripped, dysymtab + 24), U32(stripped, dysymtab + 28) })
            .IsEquivalentTo(new uint[] { 2, 2, 2, 4, 2 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Strings: 4 zero bytes, external names (definitions, then undefined in table order), then locals.
        await Assert.That(Encoding.ASCII.GetString(stripped, stroff, (int)U32(stripped, symtab + 20)).TrimEnd('\0'))
            .IsEqualTo("\0\0\0\0__mh_execute_header\0_keep\0_zundef\0_aundef\0_pext_used\0_pext_listed");
        // The stubs' indirect entries follow their symbols to the new indexes.
        int indirect = (int)U32(stripped, dysymtab + 56);
        await Assert.That(U32(stripped, indirect)).IsEqualTo(4u);
        await Assert.That(U32(stripped, indirect + 4)).IsEqualTo(0u);
        // The export trie keeps only exports that are still defined in the symbol table.
        int trieCmd = Command(stripped, 0x80000033);
        var exports = ExportTrie.Parse(stripped.AsSpan((int)U32(stripped, trieCmd + 8), (int)U32(stripped, trieCmd + 12)));
        await Assert.That(exports.Select(e => e.Name).ToArray()).IsEquivalentTo(new[] { "__mh_execute_header", "_keep" });
        // __LINKEDIT ends with the file.
        int linkedit = Command(stripped, 0x19) + 72 + 160;
        await Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(stripped.AsSpan(linkedit + 40)) + BinaryPrimitives.ReadUInt64LittleEndian(stripped.AsSpan(linkedit + 48))).IsEqualTo((ulong)stripped.Length);
    }

    [Test]
    public async Task MissingListedSymbolsAreAnErrorWithoutDashI()
    {
        await Assert.That(() => Strip.StripThin(Executable(), ["_not_there"], ignoreMissing: false)).Throws<AppleToolException>();
    }

    // The writer Apple's strip uses: entries sorted by name, the root sized for 5-byte child
    // offsets, other nodes numbered children first.
    [Test]
    public async Task ExportTrieIsLaidOutAsDyldsWriterDoes()
    {
        byte[] trie = ExportTrie.Build(
        [
            new("_read", 0, 0x30, 0, null),
            new("_foo", 0, 0x10, 0, null),
            new("_fop", 0, 0x20, 0, null),
        ]);

        // Root: no terminal, 1 child, "_\0", 5 bytes reserved for the offset = 9 bytes; the first
        // node written after it is the first leaf ("_foo"), and the "_" node comes last.
        await Assert.That(trie[0..4]).IsEquivalentTo(new byte[] { 0, 1, (byte)'_', 0 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(trie[9..13]).IsEquivalentTo(new byte[] { 2, 0, 0x10, 0 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(trie.Length % 8).IsEqualTo(0);
        await Assert.That(ExportTrie.Parse(trie).Select(e => (e.Name, e.Address)).ToArray())
            .IsEquivalentTo(new[] { ("_foo", 0x10UL), ("_fop", 0x20UL), ("_read", 0x30UL) });
    }
}
