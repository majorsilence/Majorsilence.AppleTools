using System.Text;

namespace Majorsilence.AppleTools;

/// <summary>
/// dyld's export trie: parsing, and rebuilding with only some of the exports as Apple's strip does
/// (dyld's other-tools/prune_trie.cpp with mach_o_writer/ExportsTrieWriter.cpp): the kept exports
/// sorted by name, the tree built from the sorted list, the root node sized for 5-byte child
/// offsets, the other nodes numbered children first, padded to 8 bytes; the new trie is written
/// over the start of the old one and the rest of the old space is left as it was.
/// </summary>
public static class ExportTrie
{
    const ulong FlagReexport = 0x08, FlagStubAndResolver = 0x10, FlagFunctionVariant = 0x20;

    public sealed record Export(string Name, ulong Flags, ulong Address, ulong Other, string? ImportName);

    public static List<Export> Parse(ReadOnlySpan<byte> trie)
    {
        var found = new List<(int NodeOffset, Export Export)>();
        if (trie.Length > 0)
            Walk(trie.ToArray(), 0, "", found);
        return [.. found.OrderBy(e => e.NodeOffset).Select(e => e.Export)];
    }

    static void Walk(byte[] t, int p, string prefix, List<(int, Export)> found)
    {
        if (p >= t.Length)
            throw new AppleToolException("apple-tools: malformed export trie (node past the end).");
        ulong terminalSize = Uleb(t, ref p);
        int children = p + (int)terminalSize;
        if (terminalSize != 0)
        {
            int nodeOffset = p;
            ulong flags = Uleb(t, ref p);
            if ((flags & FlagReexport) != 0)
            {
                ulong ordinal = Uleb(t, ref p);
                int e = Array.IndexOf(t, (byte)0, p);
                found.Add((nodeOffset, new Export(prefix, flags, 0, ordinal, Encoding.UTF8.GetString(t, p, e - p))));
            }
            else
            {
                ulong address = Uleb(t, ref p);
                ulong other = (flags & (FlagStubAndResolver | FlagFunctionVariant)) != 0 ? Uleb(t, ref p) : 0;
                found.Add((nodeOffset, new Export(prefix, flags, address, other, null)));
            }
        }
        p = children;
        int count = t[p++];
        for (int i = 0; i < count; i++)
        {
            int e = Array.IndexOf(t, (byte)0, p);
            string edge = Encoding.UTF8.GetString(t, p, e - p);
            p = e + 1;
            int child = (int)Uleb(t, ref p);
            if (child == 0)
                throw new AppleToolException("apple-tools: malformed export trie (child offset of zero).");
            Walk(t, child, prefix + edge, found);
        }
    }

    /// <summary>Rewrites <paramref name="trie"/> in place with only the exports <paramref name="keep"/> accepts.</summary>
    public static void Prune(Span<byte> trie, Func<string, bool> keep)
    {
        var exports = Parse(trie);
        var kept = exports.Where(e => keep(e.Name)).ToList();
        if (kept.Count == exports.Count)
            return;
        byte[] rebuilt = Build(kept);
        int padding = trie.Length % 8 != 0 ? (4 - rebuilt.Length % 4) % 4 : (8 - rebuilt.Length % 8) % 8;
        if (rebuilt.Length + padding > trie.Length)
            throw new AppleToolException($"apple-tools: new export trie is larger ({rebuilt.Length}) than the original ({trie.Length}).");
        rebuilt.CopyTo(trie);
        trie.Slice(rebuilt.Length, padding).Clear();
    }

    sealed class Node(byte[] cumulative)
    {
        public readonly byte[] Cumulative = cumulative;
        public readonly List<(byte[] Edge, Node Child)> Children = [];
        public byte[]? Terminal;
        public uint Offset, Size;

        public void UpdateOffset(ref uint cur)
        {
            Size = 1;
            if (Terminal is not null)
            {
                Size = (uint)Terminal.Length;
                Size += UlebSize(Size);
            }
            Size++;
            foreach (var (edge, child) in Children)
                Size += (uint)edge.Length + 1 + UlebSize(child.Offset);
            Offset = cur;
            cur += Size;
        }

        public void Write(byte[] o)
        {
            int p = (int)Offset;
            if (Terminal is not null)
            {
                p = WriteUleb(o, p, (ulong)Terminal.Length);
                Terminal.CopyTo(o, p);
                p += Terminal.Length;
            }
            else
            {
                o[p++] = 0;
            }
            o[p++] = (byte)Children.Count;
            foreach (var (edge, child) in Children)
            {
                edge.CopyTo(o, p);
                p += edge.Length;
                o[p++] = 0;
                p = WriteUleb(o, p, child.Offset);
            }
            foreach (var (_, child) in Children)
                child.Write(o);
        }
    }

    sealed record Entry(byte[] Name, byte[] Payload);

    public static byte[] Build(IReadOnlyList<Export> exports)
    {
        var entries = exports.Select(e => new Entry(Encoding.UTF8.GetBytes(e.Name), Terminal(e))).ToList();
        entries.Sort((a, b) => a.Name.AsSpan().SequenceCompareTo(b.Name));
        var root = new Node([]);
        if (entries.Count > 0)
            BuildSubtree(root, 0, entries);

        // The root's size assumes 5-byte child offsets; every other node follows, children first.
        uint cur = 0;
        foreach (var (_, child) in root.Children)
            child.Offset = uint.MaxValue;
        root.UpdateOffset(ref cur);
        foreach (var (_, child) in root.Children)
            Postorder(child, ref cur);
        uint size = (cur + 7) & ~7u;
        var o = new byte[size];
        root.Write(o);
        return o;
    }

    static void Postorder(Node node, ref uint cur)
    {
        foreach (var (_, child) in node.Children)
            Postorder(child, ref cur);
        node.UpdateOffset(ref cur);
    }

    // mach_o::TrieBuilder::buildSubtree; entries are sorted by name.
    static void BuildSubtree(Node parent, int offset, List<Entry> entries)
    {
        int start = 0;
        while (start < entries.Count)
        {
            int count = entries.Count - start;
            if (count == 1)
            {
                AddTerminal(parent, entries[start]);
                return;
            }
            if (entries[start].Name.Length == offset)
            {
                AddTerminal(parent, entries[start]);
                start++;
                if (entries[start].Name.Length == offset)
                    throw new AppleToolException($"apple-tools: duplicate symbol '{Encoding.UTF8.GetString(entries[start].Name)}' in the export trie.");
                count--;
            }
            var rest = entries.GetRange(start, count);
            // nextEdgeBreak: the leading entries that share the character at offset (or, when all
            // of them share more, all of them, with offset moved to the last common character).
            int diff = FirstDifferentChar(offset, rest);
            int edgeBreak;
            if (diff != offset)
            {
                offset = diff - 1;
                edgeBreak = rest.Count;
            }
            else
            {
                byte ch = rest[0].Name[offset];
                edgeBreak = 1;
                while (edgeBreak < rest.Count && offset < rest[edgeBreak].Name.Length && rest[edgeBreak].Name[offset] == ch)
                    edgeBreak++;
            }
            var edgeNodes = rest.GetRange(0, edgeBreak);
            start += edgeBreak;
            if (edgeNodes.Count == 1)
            {
                AddTerminal(parent, edgeNodes[0]);
                continue;
            }
            int common = FirstDifferentChar(offset, edgeNodes);
            byte[] cumulative = edgeNodes[0].Name[..common];
            var child = new Node(cumulative);
            parent.Children.Add((cumulative[parent.Cumulative.Length..], child));
            BuildSubtree(child, common, edgeNodes);
        }
    }

    static int FirstDifferentChar(int offset, List<Entry> entries)
    {
        if (entries.Count < 2)
            return offset;
        byte[] front = entries[0].Name, back = entries[^1].Name;
        int diff = offset;
        while (front.Length > diff && back.Length > diff && front[diff] == back[diff])
            diff++;
        if (diff == back.Length)
            throw new AppleToolException($"apple-tools: duplicate symbol '{Encoding.UTF8.GetString(back)}' in the export trie.");
        return diff;
    }

    static void AddTerminal(Node parent, Entry entry)
    {
        if (entry.Name.Length == parent.Cumulative.Length)
        {
            parent.Terminal = entry.Payload;
            return;
        }
        var node = new Node(entry.Name) { Terminal = entry.Payload };
        parent.Children.Add((entry.Name[parent.Cumulative.Length..], node));
    }

    static byte[] Terminal(Export e)
    {
        var t = new List<byte>();
        if ((e.Flags & FlagReexport) != 0)
        {
            AppendUleb(t, e.Flags);
            AppendUleb(t, e.Other);
            string import = e.ImportName == e.Name ? "" : e.ImportName ?? "";
            t.AddRange(Encoding.UTF8.GetBytes(import));
            t.Add(0);
        }
        else if ((e.Flags & (FlagStubAndResolver | FlagFunctionVariant)) != 0)
        {
            AppendUleb(t, e.Flags);
            AppendUleb(t, e.Address);
            AppendUleb(t, e.Other);
        }
        else
        {
            AppendUleb(t, e.Flags);
            AppendUleb(t, e.Address);
        }
        return [.. t];
    }

    static int WriteUleb(byte[] o, int p, ulong v)
    {
        do
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            if (v != 0)
                b |= 0x80;
            o[p++] = b;
        } while (v != 0);
        return p;
    }

    static uint UlebSize(ulong v)
    {
        uint n = 0;
        do { v >>= 7; n++; } while (v != 0);
        return n;
    }

    static void AppendUleb(List<byte> o, ulong v)
    {
        do
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            if (v != 0)
                b |= 0x80;
            o.Add(b);
        } while (v != 0);
    }

    static ulong Uleb(byte[] d, ref int p)
    {
        ulong v = 0;
        int shift = 0;
        byte b;
        do { b = d[p++]; v |= (ulong)(b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
        return v;
    }
}
