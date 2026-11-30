using System.Buffers.Binary;
using System.Text;

namespace Majorsilence.AppleTools;

/// <summary>
/// <c>strip -s &lt;list&gt; [-i]</c> on a linked executable, as Apple's strip (cctools) does it: the
/// symbol table keeps the undefined symbols, the global symbols named in the list, weak and
/// dynamically referenced definitions, and private externs that are listed or used through the
/// indirect symbol table; the debug map (stabs) and every other local symbol go. The tables are
/// laid out again after the rest of __LINKEDIT, in cctools' order, with its string table layout,
/// so the output is the same bytes. The code signature is carried over as is (it no longer
/// matches; the build signs the file afterwards).
/// </summary>
public static class Strip
{
    const uint MhMagic64 = 0xfeedfacf, MhExecute = 2, MhDyldLink = 0x4;
    const uint LcSegment64 = 0x19, LcSymtab = 0x2, LcDysymtab = 0xb, LcCodeSignature = 0x1d;
    const byte NStab = 0xe0, NPext = 0x10, NType = 0x0e, NExt = 0x01, NUndf = 0x0, NAbs = 0x2, NSect = 0xe, NPbud = 0xc, NOpt = 0x3c;
    const ushort ReferencedDynamically = 0x10, NWeakDef = 0x80;
    const uint IndirectLocal = 0x80000000, IndirectAbs = 0x40000000;

    /// <summary>Strips <paramref name="file"/> in place, keeping the global symbols in <paramref name="saveList"/>.</summary>
    public static void Run(string file, IReadOnlyCollection<string> saveList, bool ignoreMissing)
    {
        byte[] data = File.ReadAllBytes(file);
        byte[] result = Lipo.IsFat(data)
            ? Lipo.Create(Lipo.Slices(data).Select(s => s with { Data = StripThin(s.Data, saveList, ignoreMissing) }))
            : StripThin(data, saveList, ignoreMissing);
        File.WriteAllBytes(file, result);
    }

    /// <summary>The symbol names in a -s file: one per line, surrounding white space ignored.</summary>
    public static List<string> ReadList(string path) =>
        [.. File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0)];

    sealed record Nlist(uint Strx, byte Type, byte Sect, ushort Desc, ulong Value);

    public static byte[] StripThin(byte[] input, IReadOnlyCollection<string> saveList, bool ignoreMissing)
    {
        if (input.Length < 32 || U32(input, 0) != MhMagic64)
            throw new AppleToolException("apple-tools: strip: not a 64-bit Mach-O file.");
        uint fileType = U32(input, 12), flags = U32(input, 24), ncmds = U32(input, 16);
        // Only what the workload asks for: a linked executable. Anything else is left as it is.
        if (fileType != MhExecute || (flags & MhDyldLink) == 0)
            return input;

        byte[] d = (byte[])input.Clone();
        int symtabCmd = -1, dysymtabCmd = -1, codeSigCmd = -1, linkeditCmd = -1;
        uint trieOff = 0, trieSize = 0;
        var sections = new List<(int Offset, uint Flags)>(); // section header offsets, in order
        int off = 32;
        for (uint i = 0; i < ncmds; i++)
        {
            uint cmd = U32(d, off), size = U32(d, off + 4);
            switch (cmd)
            {
                case LcSymtab: symtabCmd = off; break;
                case LcDysymtab: dysymtabCmd = off; break;
                case LcCodeSignature: codeSigCmd = off; break;
                case 0x22 or 0x80000022: trieOff = U32(d, off + 40); trieSize = U32(d, off + 44); break; // LC_DYLD_INFO(_ONLY)
                case 0x80000033: trieOff = U32(d, off + 8); trieSize = U32(d, off + 12); break;         // LC_DYLD_EXPORTS_TRIE
                case LcSegment64:
                    if (Encoding.ASCII.GetString(d, off + 8, 16).TrimEnd('\0') == "__LINKEDIT")
                        linkeditCmd = off;
                    uint nsects = U32(d, off + 64);
                    for (int s = 0; s < nsects; s++)
                        sections.Add((off + 72 + 80 * s, U32(d, off + 72 + 80 * s + 64)));
                    break;
            }
            off += (int)size;
        }
        if (symtabCmd < 0 || dysymtabCmd < 0 || linkeditCmd < 0)
            return input;

        uint symoff = U32(d, symtabCmd + 8), nsyms = U32(d, symtabCmd + 12), stroff = U32(d, symtabCmd + 16), strsize = U32(d, symtabCmd + 20);
        uint indirectoff = U32(d, dysymtabCmd + 56), nindirect = U32(d, dysymtabCmd + 60);
        if (U32(d, dysymtabCmd + 64) != 0 || U32(d, dysymtabCmd + 72) != 0 || U32(d, dysymtabCmd + 32) != 0 || U32(d, dysymtabCmd + 40) != 0 || U32(d, dysymtabCmd + 48) != 0)
            throw new AppleToolException("apple-tools: strip: executables with relocation entries, a table of contents, a module table or a reference table are not supported.");
        uint codeSigOff = codeSigCmd >= 0 ? U32(d, codeSigCmd + 8) : 0, codeSigSize = codeSigCmd >= 0 ? U32(d, codeSigCmd + 12) : 0;
        // The symbol table, indirect table, strings and signature are laid out again from symoff:
        // everything else in __LINKEDIT must come before them.
        ulong linkeditOff = U64(d, linkeditCmd + 40);
        if (indirectoff != 0 && indirectoff < symoff || stroff < symoff || codeSigCmd >= 0 && codeSigOff < symoff)
            throw new AppleToolException("apple-tools: strip: unsupported __LINKEDIT layout (the symbol table is not after the other link edit data).");

        var symbols = new Nlist[nsyms];
        for (int i = 0; i < nsyms; i++)
        {
            int n = (int)symoff + 16 * i;
            symbols[i] = new Nlist(U32(d, n), d[n + 4], d[n + 5], U16(d, n + 6), U64(d, n + 8));
        }
        string Name(uint strx) => strx == 0 ? "" : CString(d, (int)(stroff + strx));
        byte[] NameBytes(uint strx)
        {
            int start = (int)(stroff + strx), end = Array.IndexOf(d, (byte)0, start);
            return d.AsSpan(start, end - start).ToArray();
        }
        var indirect = new uint[nindirect];
        for (int i = 0; i < nindirect; i++)
            indirect[i] = U32(d, (int)indirectoff + 4 * i);
        var usedByIndirect = new HashSet<uint>(indirect);
        var save = new HashSet<string>(saveList, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Which symbols to keep (cctools strip_symtab for a dyld executable with -s).
        var saves = new int[nsyms]; // 0 = dropped, else kind: 1 local, 2 extdef, 3 undef
        for (uint i = 0; i < nsyms; i++)
        {
            var s = symbols[i];
            byte type = (byte)(s.Type & NType);
            if ((s.Type & NStab) != 0)
                continue;
            if (type == NSect && (s.Sect == 0 || s.Sect > sections.Count))
                throw new AppleToolException($"apple-tools: strip: bad n_sect for symbol table entry {i}.");
            if ((s.Type & NExt) == 0)
            {
                if ((s.Type & NPext) != 0)
                {
                    string name = Name(s.Strx);
                    if (save.Contains(name))
                    {
                        seen.Add(name);
                        saves[i] = 1;
                    }
                    else if (usedByIndirect.Contains(i))
                    {
                        saves[i] = 1;
                    }
                }
                continue;
            }
            if ((type == NUndf && s.Value == 0) || type == NPbud)
            {
                saves[i] = 3;
                continue;
            }
            string global = Name(s.Strx);
            if (save.Contains(global))
            {
                seen.Add(global);
                saves[i] = type == NUndf || type == NPbud ? 3 : 2;
                continue;
            }
            if (type == NSect && (s.Desc & NWeakDef) != 0)
                saves[i] = 2;
            else if ((s.Desc & ReferencedDynamically) != 0)
                saves[i] = type == NUndf || type == NPbud ? 3 : 2;
        }
        if (!ignoreMissing && save.Except(seen).ToList() is { Count: > 0 } missing)
            throw new AppleToolException($"apple-tools: strip: symbols listed in the -s file are not in the file: {string.Join(", ", missing)}");

        // Strings: 4 zero bytes, the external strings (definitions, then undefined symbols, in
        // symbol order), then the local strings (each once, in order of first use).
        var locals = Enumerable.Range(0, (int)nsyms).Where(i => saves[i] == 1).ToList();
        var extdefs = Enumerable.Range(0, (int)nsyms).Where(i => saves[i] == 2).ToList();
        var undefs = Enumerable.Range(0, (int)nsyms).Where(i => saves[i] == 3).ToList();
        int extSize = extdefs.Concat(undefs).Where(i => symbols[i].Strx != 0).Sum(i => NameBytes(symbols[i].Strx).Length + 1);
        var localStrx = locals.Where(i => symbols[i].Strx != 0).Select(i => symbols[i].Strx).Distinct().ToList();
        int localSize = localStrx.Sum(x => NameBytes(x).Length + 1);
        bool hack = locals.Count == 0 && nindirect != 0;
        const string HackString = "radr://5614542";
        int strsizeNew = 4 + extSize + localSize + (hack ? HackString.Length + 1 : 0);
        strsizeNew = (strsizeNew + 7) & ~7;
        var strings = new byte[strsizeNew];
        int p = 4, q = 4 + extSize;

        var newSymbols = new List<Nlist>();
        var newIndex = new Dictionary<int, uint>();
        if (hack)
        {
            Encoding.ASCII.GetBytes(HackString).CopyTo(strings, q);
            newSymbols.Add(new Nlist((uint)q, NOpt, 0, 0, 0x05614542));
            q += HackString.Length + 1;
        }
        var localNew = new Dictionary<uint, uint>();
        foreach (int i in locals)
        {
            var s = symbols[i];
            uint strx = 0;
            if (s.Strx != 0 && !localNew.TryGetValue(s.Strx, out strx))
            {
                byte[] name = NameBytes(s.Strx);
                name.CopyTo(strings, q);
                strx = (uint)q;
                localNew[s.Strx] = strx;
                q += name.Length + 1;
            }
            newIndex[i] = (uint)newSymbols.Count;
            newSymbols.Add(s with { Strx = strx });
        }
        foreach (int i in extdefs)
        {
            var s = symbols[i];
            uint strx = 0;
            if (s.Strx != 0)
            {
                byte[] name = NameBytes(s.Strx);
                name.CopyTo(strings, p);
                strx = (uint)p;
                p += name.Length + 1;
            }
            newIndex[i] = (uint)newSymbols.Count;
            newSymbols.Add(s with { Strx = strx });
        }
        var undefNew = new List<(int Index, Nlist Symbol, byte[] Name)>();
        foreach (int i in undefs)
        {
            var s = symbols[i];
            uint strx = 0;
            byte[] name = s.Strx != 0 ? NameBytes(s.Strx) : [];
            if (s.Strx != 0)
            {
                name.CopyTo(strings, p);
                strx = (uint)p;
                p += name.Length + 1;
            }
            undefNew.Add((i, s with { Strx = strx }, name));
        }
        undefNew.Sort((a, b) => a.Name.AsSpan().SequenceCompareTo(b.Name));
        foreach (var (i, s, _) in undefNew)
        {
            newIndex[i] = (uint)newSymbols.Count;
            newSymbols.Add(s);
        }

        // The export trie keeps only the exports still in the symbol table, rebuilt as ld64's
        // prune_trie does, in the space the old one had.
        if (trieSize != 0)
        {
            var kept = new HashSet<string>(extdefs.Select(i => Name(symbols[i].Strx)), StringComparer.Ordinal);
            ExportTrie.Prune(d.AsSpan((int)trieOff, (int)trieSize), name => kept.Contains(name));
        }

        // The indirect symbol table: new indexes; a dropped definition behind a non-lazy pointer
        // becomes INDIRECT_SYMBOL_LOCAL with its address written into the pointer.
        var newIndirect = (uint[])indirect.Clone();
        foreach (var (hdr, sflags) in sections)
        {
            uint stype = sflags & 0xff;
            int stride = stype is 0x6 or 0x7 or 0x10 or 0x14 ? 8 : stype == 0x8 ? (int)U32(d, hdr + 72) : 0; // reserved2: the stub size
            if (stride == 0)
                continue;
            uint reserved1 = U32(d, hdr + 68);
            ulong size = U64(d, hdr + 40);
            uint contents = U32(d, hdr + 48);
            int nitems = (int)(size / (ulong)stride);
            for (int k = 0; k < nitems; k++)
            {
                uint index = indirect[reserved1 + k];
                if (index is IndirectLocal or IndirectAbs or (IndirectLocal | IndirectAbs))
                    continue;
                if (newIndex.TryGetValue((int)index, out uint ni))
                {
                    newIndirect[reserved1 + k] = ni;
                    continue;
                }
                var s = symbols[index];
                byte type = (byte)(s.Type & NType);
                if (type != NUndf && type != NPbud && stype == 0x6)
                {
                    newIndirect[reserved1 + k] = IndirectLocal | (type == NAbs ? IndirectAbs : 0);
                    BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan((int)contents + k * 8), s.Value);
                    continue;
                }
                throw new AppleToolException($"apple-tools: strip: symbols referenced by indirect symbol table entries that can't be stripped: {Name(s.Strx)}");
            }
        }

        // Lay out the tables again from symoff.
        var output = new MemoryStream();
        output.Write(d, 0, (int)symoff);
        foreach (var s in newSymbols)
        {
            output.Write(LE32(s.Strx));
            output.WriteByte(s.Type);
            output.WriteByte(s.Sect);
            output.Write(LE16(s.Desc));
            output.Write(LE64(s.Value));
        }
        long newIndirectOff = nindirect != 0 ? output.Length : 0;
        foreach (uint x in newIndirect)
            output.Write(LE32(x));
        // cctools keeps the padding the input had after the indirect table (to align the strings).
        long indirectEnd = indirectoff + 4L * nindirect;
        if (nindirect != 0 && stroff > indirectEnd && stroff - indirectEnd < 8)
            output.Write(new byte[stroff - indirectEnd]);
        long newStroff = output.Length;
        output.Write(strings);
        long newCodeSigOff = 0;
        if (codeSigCmd >= 0)
        {
            while (output.Length % 16 != 0)
                output.WriteByte(0);
            newCodeSigOff = output.Length;
            output.Write(input, (int)codeSigOff, (int)codeSigSize);
        }
        byte[] o = output.ToArray();

        W32(o, symtabCmd + 8, symoff);
        W32(o, symtabCmd + 12, (uint)newSymbols.Count);
        W32(o, symtabCmd + 16, (uint)newStroff);
        W32(o, symtabCmd + 20, (uint)strings.Length);
        W32(o, dysymtabCmd + 8, 0);
        W32(o, dysymtabCmd + 12, (uint)(locals.Count + (hack ? 1 : 0)));
        W32(o, dysymtabCmd + 16, (uint)(locals.Count + (hack ? 1 : 0)));
        W32(o, dysymtabCmd + 20, (uint)extdefs.Count);
        W32(o, dysymtabCmd + 24, (uint)(locals.Count + (hack ? 1 : 0) + extdefs.Count));
        W32(o, dysymtabCmd + 28, (uint)undefs.Count);
        W32(o, dysymtabCmd + 56, (uint)newIndirectOff);
        if (codeSigCmd >= 0)
            W32(o, codeSigCmd + 8, (uint)newCodeSigOff);
        ulong linkeditSize = (ulong)o.Length - linkeditOff;
        W64(o, linkeditCmd + 48, linkeditSize);
        W64(o, linkeditCmd + 32, (linkeditSize + 0x3fff) & ~0x3fffUL);
        return o;
    }

    static ushort U16(byte[] d, int p) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p));
    static uint U32(byte[] d, int p) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p));
    static ulong U64(byte[] d, int p) => BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p));
    static void W32(byte[] d, int p, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(p), v);
    static void W64(byte[] d, int p, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(p), v);
    static byte[] LE16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }
    static byte[] LE32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    static byte[] LE64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); return b; }

    static string CString(byte[] d, int p)
    {
        int e = Array.IndexOf(d, (byte)0, p);
        return Encoding.UTF8.GetString(d, p, (e < 0 ? d.Length : e) - p);
    }
}
