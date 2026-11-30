using System.Buffers.Binary;
using System.Text;

namespace Majorsilence.AppleTools;

/// <summary>
/// Turns a compiled code requirement expression back into codesign's text form, as a bundle's
/// CodeResources records a nested bundle's designated requirement. Covers the operations codesign
/// and this package put in designated requirements; checked against <c>csreq -t</c>.
/// </summary>
public static class Requirements
{
    const uint OpFalse = 0, OpTrue = 1, OpIdent = 2, OpAppleAnchor = 3, OpAnchorHash = 4, OpAnd = 6, OpOr = 7,
        OpCdHash = 8, OpNot = 9, OpCertField = 11, OpCertGeneric = 14, OpAppleGenericAnchor = 15;

    /// <summary>Decompiles a requirement expression (the bytes after a requirement blob's kind).</summary>
    public static string Decompile(ReadOnlySpan<byte> expression)
    {
        var reader = new Reader(expression.ToArray());
        var sb = new StringBuilder();
        Expr(ref reader, sb, OpTrue);
        return sb.ToString();
    }

    // `parent` decides parentheses: an "or" inside an "and" (or a "not") is bracketed, as csreq does.
    static void Expr(ref Reader r, StringBuilder sb, uint parent)
    {
        uint op = r.UInt() & 0x00FFFFFF;
        switch (op)
        {
            case OpFalse: sb.Append("never"); break;
            case OpTrue: sb.Append("always"); break;
            case OpIdent: sb.Append("identifier ").Append(Value(r.Data())); break;
            case OpAppleAnchor: sb.Append("anchor apple"); break;
            case OpAppleGenericAnchor: sb.Append("anchor apple generic"); break;
            case OpAnchorHash:
                sb.Append("certificate ").Append(Slot(r.Int())).Append(" = ").Append(Hash(r.Data()));
                break;
            case OpCdHash: sb.Append("cdhash ").Append(Hash(r.Data())); break;
            case OpNot:
                sb.Append("! ");
                Expr(ref r, sb, OpNot);
                break;
            case OpAnd or OpOr:
            {
                bool paren = op == OpOr && parent is OpAnd or OpNot;
                if (paren)
                    sb.Append('(');
                Expr(ref r, sb, op);
                sb.Append(op == OpAnd ? " and " : " or ");
                Expr(ref r, sb, op);
                if (paren)
                    sb.Append(')');
                break;
            }
            case OpCertField:
            {
                string slot = Slot(r.Int());
                string field = Encoding.UTF8.GetString(r.Data());
                sb.Append("certificate ").Append(slot).Append('[').Append(field).Append(']');
                Match(ref r, sb);
                break;
            }
            case OpCertGeneric:
            {
                string slot = Slot(r.Int());
                string oid = Oid(r.Data());
                sb.Append("certificate ").Append(slot).Append("[field.").Append(oid).Append(']');
                Match(ref r, sb);
                break;
            }
            default:
                throw new AppleToolException($"apple-tools: unsupported code requirement operation {op}.");
        }
    }

    static void Match(ref Reader r, StringBuilder sb)
    {
        uint match = r.UInt();
        string op = match switch
        {
            0 => "",
            1 => " = ",
            2 => " ~ ",
            5 => " < ",
            6 => " > ",
            7 => " <= ",
            8 => " >= ",
            3 or 4 => " = ",
            _ => throw new AppleToolException($"apple-tools: unsupported code requirement match {match}."),
        };
        if (match == 0)
        {
            sb.Append(" /* exists */");
            return;
        }
        string value = Value(r.Data());
        sb.Append(op).Append(match == 4 ? "*" : "").Append(value).Append(match == 3 ? "*" : "");
    }

    static string Slot(int slot) => slot switch { 0 => "leaf", -1 => "root", _ => slot.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    static string Hash(byte[] data) => "H\"" + Convert.ToHexString(data).ToLowerInvariant() + "\"";

    // Bare when it is letters and digits only and does not start with a digit; quoted otherwise,
    // with quotes and backslashes escaped.
    static string Value(byte[] data)
    {
        string s = Encoding.UTF8.GetString(data);
        if (s.Length > 0 && !char.IsAsciiDigit(s[0]) && s.All(char.IsAsciiLetterOrDigit))
            return s;
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    // DER object identifier contents -> "1.2.840.113635.100.6.2.1".
    static string Oid(byte[] der)
    {
        var parts = new List<ulong>();
        ulong value = 0;
        foreach (byte b in der)
        {
            value = (value << 7) | (uint)(b & 0x7f);
            if ((b & 0x80) != 0)
                continue;
            if (parts.Count == 0)
            {
                ulong first = Math.Min(value / 40, 2);
                parts.Add(first);
                parts.Add(value - 40 * first);
            }
            else
            {
                parts.Add(value);
            }
            value = 0;
        }
        return string.Join('.', parts);
    }

    ref struct Reader(byte[] data)
    {
        int _pos;

        public uint UInt()
        {
            if (_pos + 4 > data.Length)
                throw new AppleToolException("apple-tools: truncated code requirement.");
            uint v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(_pos));
            _pos += 4;
            return v;
        }

        public int Int() => (int)UInt();

        public byte[] Data()
        {
            int length = (int)UInt();
            if (length < 0 || _pos + length > data.Length)
                throw new AppleToolException("apple-tools: truncated code requirement.");
            byte[] d = data.AsSpan(_pos, length).ToArray();
            _pos += (length + 3) & ~3;
            return d;
        }
    }
}
