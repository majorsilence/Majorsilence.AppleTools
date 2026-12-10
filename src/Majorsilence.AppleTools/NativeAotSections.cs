using System.Buffers.Binary;

namespace Majorsilence.AppleTools;

/// <summary>
/// Gives a zig-linked Native AOT executable the code ranges its runtime needs.
///
/// Native AOT's bootstrapper (libbootstrapper.o / libbootstrapperdll.o) registers the app's managed
/// code and unboxing stubs with the runtime as the linker-made symbols
/// <c>section$start$__TEXT$__managedcode</c> ... <c>section$end$__TEXT$__unbox</c>. ld64 keeps the
/// ILCompiler object's <c>__TEXT,__managedcode</c> and <c>__TEXT,__unbox</c> sections as sections of
/// their own; zig's linker moves everything that holds instructions into <c>__TEXT,__text</c> and
/// leaves those two empty. The runtime then takes no return address for managed code, and the
/// first garbage collection that walks a managed frame stops the app
/// (<c>StackFrameIterator::CalculateCurrentMethodState</c>, <c>RhFailFast</c>).
///
/// The code itself is intact and contiguous - zig moves each object's section as one run, with
/// its unwind information - so after the link this finds where it went (from the addresses of the
/// ILCompiler object's own symbols) and points the bootstrapper's six references at it. They are
/// GOT loads (<c>adrp</c> + <c>ldr</c>, <c>movq @GOTPCREL</c>); they become address computations
/// (<c>adrp</c> + <c>add</c>, <c>leaq</c>), as ld64 relaxes GOT loads of local symbols itself.
///
/// Before the link, <see cref="LinkableCopy"/> handles the other difference that matters to Native
/// AOT: its exception and GC information.
/// </summary>
public static class NativeAotSections
{
    const uint CpuArm64 = 0x0100000c, CpuX86_64 = 0x01000007;
    const uint LcSymtab = 0x2, LcSegment64 = 0x19;
    const uint SAttrDebug = 0x02000000;
    const byte NStab = 0xe0, NTypeMask = 0x0e, NSect = 0x0e;

    /// <summary>
    /// ILCompiler puts each method's LSDA and GC information in <c>__DATA,.dotnet_eh_table</c>, marked
    /// <c>S_ATTR_DEBUG</c>. ld64 only leaves out the <c>__DWARF</c> segment and links that section like
    /// any other; zig's linker leaves out every section marked as debug information, so the unwind
    /// table's LSDA pointers name bytes that aren't there, and the runtime's GC reads garbage
    /// (<c>UnixNativeCodeManager::GetCodeOffset</c>). For an object with such a section in a segment
    /// the app loads (<c>__TEXT</c>, <c>__DATA</c>, <c>__DATA_CONST</c>: not <c>__DWARF</c>, nor
    /// <c>__LD</c>, whose <c>__compact_unwind</c> every clang object flags so and the linker turns
    /// into the unwind table itself), this writes a copy without the attribute next to it (the executable's debug map
    /// names the objects it was linked from, and dsymutil reads them afterwards) and returns its
    /// path; null when <paramref name="path"/> needs no copy.
    /// </summary>
    public static string? LinkableCopy(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xfeedfacf || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12)) != 1)
            return null;
        bool changed = false;
        uint ncmds = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16));
        int off = 32;
        for (uint c = 0; c < ncmds && off + 8 <= data.Length; c++)
        {
            uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off)), size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 4));
            if (cmd == LcSegment64)
            {
                uint nsects = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + 64));
                for (int s = 0; s < nsects; s++)
                {
                    int so = off + 72 + 80 * s;
                    string segment = System.Text.Encoding.ASCII.GetString(data, so + 16, 16).TrimEnd('\0');
                    uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(so + 64));
                    if ((flags & SAttrDebug) != 0 && segment is "__TEXT" or "__DATA" or "__DATA_CONST")
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(so + 64), flags & ~SAttrDebug);
                        changed = true;
                    }
                }
            }
            off += (int)size;
        }
        if (!changed)
            return null;
        string copy = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileNameWithoutExtension(path) + ".apple-tools.o");
        File.WriteAllBytes(copy, data);
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(path));
        return copy;
    }

    static readonly string[] CodeSections = ["__managedcode", "__unbox"];

    static string StartSymbol(string section) => "section$start$__TEXT$" + section;
    static string EndSymbol(string section) => "section$end$__TEXT$" + section;

    /// <summary>
    /// Fixes <paramref name="executable"/> in place, given the objects the link read. Returns what
    /// was done (empty when there was nothing to do: not Native AOT, or a linker that kept the
    /// sections). Throws when the executable can't be fixed, since it would fail at run time.
    /// </summary>
    public static List<string> Fix(string executable, IEnumerable<string> objects)
    {
        var done = new List<string>();
        byte[] data = File.ReadAllBytes(executable);
        if (data.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xfeedfacf)
            return done;
        var exe = DSym.MachO.Parse(data, executable);
        if (!exe.Symbols.Any(s => s.Name == StartSymbol("__managedcode")))
            return done;
        if (exe.Find("__TEXT", "__managedcode") is { Size: > 0 })
            return done;
        var text = exe.Find("__TEXT", "__text")
            ?? throw new AppleToolException($"apple-tools: {executable} has no __TEXT,__text section.");

        // Addresses of the executable's symbols defined in __text, for names it has once.
        int textIndex = exe.Sections.IndexOf(text) + 1;
        var addresses = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in exe.Symbols)
        {
            if ((s.Type & NStab) != 0 || (s.Type & NTypeMask) != NSect || s.Sect != textIndex)
                continue;
            if (!addresses.TryAdd(s.Name, s.Value) && addresses[s.Name] != s.Value)
                ambiguous.Add(s.Name);
        }
        foreach (var name in ambiguous)
            addresses.Remove(name);

        var parsed = new List<(string Path, DSym.MachO Object)>();
        foreach (var path in objects.Distinct(StringComparer.Ordinal))
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 32 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0xfeedfacf && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)) == 1)
                parsed.Add((path, DSym.MachO.Parse(bytes, path)));
        }

        // Where each section's code went.
        var targets = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var name in CodeSections)
        {
            var holders = parsed.Where(p => p.Object.Find("__TEXT", name) is { Size: > 0 }).ToList();
            if (holders.Count == 0)
                continue;
            if (holders.Count > 1)
                throw new AppleToolException($"apple-tools: more than one object has a __TEXT,{name} section ({string.Join(", ", holders.Select(h => Path.GetFileName(h.Path)))}); a Native AOT link has one.");
            var (path, obj) = holders[0];
            var section = obj.Find("__TEXT", name)!;
            ulong start = Placement(obj, section, addresses, path, executable);
            if (start < text.Addr || start + section.Size > text.Addr + text.Size)
                throw new AppleToolException($"apple-tools: {Path.GetFileName(path)}'s __TEXT,{name} was not linked into __TEXT,__text of {executable}.");
            targets[StartSymbol(name)] = start;
            targets[EndSymbol(name)] = start + section.Size;
            done.Add($"__TEXT,{name}: 0x{start:x}-0x{start + section.Size:x}");
        }
        if (targets.Count == 0)
            return done;

        // The bootstrapper's references.
        int patched = 0;
        foreach (var (path, obj) in parsed)
        {
            for (int si = 0; si < obj.Sections.Count; si++)
            {
                var section = obj.Sections[si];
                for (int r = 0; r < section.NReloc; r++)
                {
                    int ro = (int)section.RelOff + 8 * r;
                    int address = BinaryPrimitives.ReadInt32LittleEndian(obj.Data.AsSpan(ro));
                    uint info = BinaryPrimitives.ReadUInt32LittleEndian(obj.Data.AsSpan(ro + 4));
                    if (address < 0 || (info & (1u << 27)) == 0)
                        continue;
                    int symbol = (int)(info & 0xffffff), type = (int)(info >> 28);
                    if (symbol >= obj.Symbols.Count || !targets.TryGetValue(obj.Symbols[symbol].Name, out ulong target))
                        continue;
                    ulong at = Containing(obj, si + 1, section, (ulong)address, addresses, path, executable);
                    PatchReference(data, exe, at, type, target, obj.CpuType, $"{Path.GetFileName(path)}+0x{address:x} ({obj.Symbols[symbol].Name})");
                    patched++;
                }
            }
        }
        if (patched == 0)
            throw new AppleToolException($"apple-tools: {executable} is a Native AOT executable, but no linked object references its code sections (section$start$__TEXT$__managedcode); the runtime could not find its managed code.");

        // The symbols themselves, for debuggers and later tools.
        var symtab = exe.Commands.First(c => c.Cmd == LcSymtab);
        int symoff = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(symtab.Offset + 8));
        for (int i = 0; i < exe.Symbols.Count; i++)
            if (targets.TryGetValue(exe.Symbols[i].Name, out ulong value))
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(symoff + 16 * i + 8), value);

        File.WriteAllBytes(executable, data);
        done.Add($"{patched} references in the bootstrapper");
        return done;
    }

    /// <summary>
    /// The address <paramref name="section"/>'s start went to: every symbol of the section the
    /// executable has must agree on it, or the section wasn't moved as one run.
    /// </summary>
    static ulong Placement(DSym.MachO obj, DSym.Section section, Dictionary<string, ulong> addresses, string path, string executable)
    {
        int index = obj.Sections.IndexOf(section) + 1;
        ulong? start = null;
        foreach (var s in obj.Symbols)
        {
            if ((s.Type & NStab) != 0 || (s.Type & NTypeMask) != NSect || s.Sect != index || !addresses.TryGetValue(s.Name, out ulong final))
                continue;
            ulong candidate = final - (s.Value - section.Addr);
            if (start is ulong known && known != candidate)
                throw new AppleToolException($"apple-tools: the linker did not keep {Path.GetFileName(path)}'s __TEXT,{section.Name} in one piece in {executable} ({s.Name} moved by 0x{candidate:x}, not 0x{known:x}); the Native AOT runtime could not find its managed code.");
            start = candidate;
        }
        return start ?? throw new AppleToolException($"apple-tools: none of {Path.GetFileName(path)}'s __TEXT,{section.Name} symbols are in {executable}, so where its code went is unknown.");
    }

    /// <summary>The executable address of <paramref name="offset"/> in an object's section, through the symbol that starts its atom.</summary>
    static ulong Containing(DSym.MachO obj, int sectionIndex, DSym.Section section, ulong offset, Dictionary<string, ulong> addresses, string path, string executable)
    {
        ulong atom = 0;
        bool any = false;
        foreach (var s in obj.Symbols)
            if ((s.Type & NStab) == 0 && (s.Type & NTypeMask) == NSect && s.Sect == sectionIndex && s.Value - section.Addr <= offset && s.Value - section.Addr >= atom)
            {
                atom = s.Value - section.Addr;
                any = true;
            }
        if (any)
            foreach (var s in obj.Symbols)
                if ((s.Type & NStab) == 0 && (s.Type & NTypeMask) == NSect && s.Sect == sectionIndex && s.Value - section.Addr == atom && addresses.TryGetValue(s.Name, out ulong final))
                    return final + (offset - atom);
        throw new AppleToolException($"apple-tools: the code in {Path.GetFileName(path)} that registers the Native AOT code sections was not found in {executable} (no symbol of it there).");
    }

    static void PatchReference(byte[] data, DSym.MachO exe, ulong address, int type, ulong target, uint cpu, string what)
    {
        var section = exe.Sections.FirstOrDefault(s => s.Offset != 0 && address >= s.Addr && address + 4 <= s.Addr + s.Size)
            ?? throw new AppleToolException($"apple-tools: {what} is outside the executable's sections.");
        int at = (int)(section.Offset + (address - section.Addr));
        if (cpu == CpuArm64)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
            uint patched;
            switch (type)
            {
                // ARM64_RELOC_PAGE21, ARM64_RELOC_GOT_LOAD_PAGE21: adrp
                case 3 or 5:
                    if ((insn & 0x9f000000) != 0x90000000)
                        throw new AppleToolException($"apple-tools: expected adrp at {what}, found 0x{insn:x8}.");
                    long pages = (long)(target >> 12) - (long)(address >> 12);
                    patched = 0x90000000u | ((uint)(pages & 3) << 29) | ((uint)((pages >> 2) & 0x7ffff) << 5) | (insn & 0x1f);
                    break;
                // ARM64_RELOC_PAGEOFF12, ARM64_RELOC_GOT_LOAD_PAGEOFF12: ldr x (a GOT load) or add x (already relaxed) -> add x
                case 4 or 6:
                    if ((insn & 0xffc00000) is not (0xf9400000 or 0x91000000))
                        throw new AppleToolException($"apple-tools: expected ldr or add at {what}, found 0x{insn:x8}.");
                    patched = 0x91000000u | ((uint)(target & 0xfff) << 10) | (insn & 0x3ff);
                    break;
                default:
                    throw new AppleToolException($"apple-tools: unexpected relocation type {type} at {what}.");
            }
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), patched);
        }
        else if (cpu == CpuX86_64)
        {
            // X86_64_RELOC_SIGNED (lea), X86_64_RELOC_GOT_LOAD (movq @GOTPCREL) and X86_64_RELOC_GOT on a
            // mov (movl @GOTPCREL, the low 32 bits of the address, which the bootstrapper subtracts for
            // a section's length): the 32-bit displacement at the address, after the ModRM byte of an
            // opcode two bytes before it. mov from the GOT slot becomes lea of the address, the same
            // length, keeping any REX prefix (and with it the operand size).
            if (type is not (1 or 3 or 4) || at < 2 || data[at - 2] is not (0x8b or 0x8d) || (type == 4 && data[at - 2] != 0x8b))
                throw new AppleToolException($"apple-tools: unexpected instruction or relocation type {type} at {what}.");
            data[at - 2] = 0x8d;
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), checked((int)((long)target - (long)(address + 4))));
        }
        else
        {
            throw new AppleToolException($"apple-tools: unsupported CPU type 0x{cpu:x} for {what}.");
        }
    }
}
