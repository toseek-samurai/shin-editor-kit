using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Acornima.Ast;
using EditorKit.Core;

namespace EditorKit.JavaScript;

// Only Acornima decides the contents of each literal. The raw scan below
// establishes source widths, not the meaning of an escape or an expression.
internal static class TemplateProjection
{
    public static TextProjection? Create(TextSnapshot snapshot, string text, TemplateLiteral template)
    {
        ref readonly var parts = ref template.Quasis;
        int start = parts[0].Start;
        int end = start;
        var changes = new List<ProjectionChange>();
        foreach (var part in parts)
        {
            if (part.Value.Cooked is not { } cooked || part.End > text.Length) return null;
            if (end < part.Start) changes.Add(new(new(end, part.Start - end), "?", IsHole: true));
            if (!MapEscapes(text.AsSpan(part.Start, part.End - part.Start), cooked, part.Start, changes)) return null;
            end = part.End;
        }
        if (changes.Count > 8192) return null;
        try { return new(snapshot, new(start, end - start), changes.ToArray()); }
        catch (ArgumentException) { return null; } // Uneditable source boundary.
    }

    private static bool MapEscapes(ReadOnlySpan<char> raw, string cooked, int origin, List<ProjectionChange> changes)
    {
        int target = 0;
        for (int i = 0; i < raw.Length;)
        {
            if (changes.Count > 8192) return false;
            int start = i;
            if (raw[i] is not ('\\' or '\r'))
            {
                if (target >= cooked.Length || raw[i++] != cooked[target++]) return false;
                continue;
            }
            bool escaped = raw[i] == '\\';
            if (escaped && ++i == raw.Length) return false;
            char code = raw[i++];
            int width = 1;
            if (code == '\r' && i < raw.Length && raw[i] == '\n') i++;
            if (escaped)
            {
                switch (code)
                {
                    case '\r' or '\n' or '\u2028' or '\u2029': width = 0; break;
                    case 'x': i += 2; break;
                    case 'u' when i < raw.Length && raw[i] == '{':
                        int close = raw[i..].IndexOf('}');
                        if (close < 2 || !int.TryParse(raw.Slice(i + 1, close - 1), NumberStyles.HexNumber,
                            CultureInfo.InvariantCulture, out int scalar)) return false;
                        width = scalar > char.MaxValue ? 2 : 1;
                        i += close + 1;
                        break;
                    case 'u': i += 4; break;
                    default:
                        if (char.IsHighSurrogate(code) && i < raw.Length && char.IsLowSurrogate(raw[i]))
                        {
                            i++;
                            width = 2;
                        }
                        break;
                }
            }
            if (i > raw.Length || target + width > cooked.Length) return false;
            changes.Add(new(new(origin + start, i - start), cooked.Substring(target, width)));
            target += width;
        }
        return target == cooked.Length;
    }

    public static string Encode(string value)
    {
        if (value.AsSpan().IndexOfAny("\\`$\r\n") < 0) return value;
        var output = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\' or '`' or '$': output.Append('\\').Append(c); break;
                case '\r': output.Append("\\r"); break;
                case '\n': output.Append("\\n"); break;
                default: output.Append(c); break;
            }
        }
        return output.ToString();
    }

    // Encoding handles delimiters in new text. Also guard joins: removing the
    // x in $x{ or inserting a left brace after a literal dollar creates a hole.
    public static bool PreservesHoles(TextSnapshot snapshot, string source, ImmutableArray<TextEdit> edits)
    {
        int previousEnd = -1;
        bool dollar = false;
        foreach (var edit in edits.OrderBy(e => e.Start))
        {
            int start = snapshot.GetOffset(edit.Start);
            if (start < previousEnd) return false;
            if (start > previousEnd) dollar = start > 0 && source[start - 1] == '$';
            previousEnd = snapshot.GetOffset(edit.End);
            if (edit.Text.Length > 0)
            {
                if (dollar && edit.Text[0] == '{') return false;
                dollar = false; // inserted dollars are escaped
            }
            else if (dollar && previousEnd < source.Length && source[previousEnd] == '{') return false;
        }
        return true;
    }
}
