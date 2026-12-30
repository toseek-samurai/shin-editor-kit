using System.Text;
using EditorKit.Core;

namespace EditorKit.Markdown;

/// <summary>
/// A small, non-HTML message dialect: emphasis, inline code, web links, quotes and legacy fenced code.
/// Unrecognized syntax stays visible. No external content is loaded.
/// </summary>
public static class MessageMarkdown
{
    /// <summary>Decode a stored message into editable runs. Newlines are normalized to LF.</summary>
    public static MessageText Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var parts = new List<MessageRun>();
        string? fence = null;
        bool first = true;
        foreach (var line in source.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (fence != null && trimmed.StartsWith(fence, StringComparison.Ordinal))
            {
                fence = null;
                continue;
            }
            if (fence == null && (trimmed.StartsWith("~~~", StringComparison.Ordinal) ||
                                   trimmed.StartsWith("```", StringComparison.Ordinal)))
            {
                fence = trimmed[..3];
                continue;
            }
            if (!first) parts.Add(new("\n"));
            first = false;
            if (fence != null) parts.Add(new(line, new(MessageMark.Code)));
            else if (line.StartsWith("> ", StringComparison.Ordinal))
                Read(line, 2, line.Length, new(MessageMark.Quote), parts);
            else Read(line, 0, line.Length, default, parts);
        }
        return new(parts);
    }

    private static void Read(string text, int start, int end, MessageStyle style, List<MessageRun> parts)
    {
        // Recurse only into distinct marks (at most three) and one link.
        var plain = new StringBuilder();
        void Flush()
        {
            if (plain.Length == 0) return;
            parts.Add(new(plain.ToString(), style));
            plain.Clear();
        }
        for (int i = start; i < end;)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < end && Special(text[i + 1]))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }
            if (!style.Marks.HasFlag(MessageMark.Code))
            {
                if (c == '[' && style.Link == null && TryLink(text, i, end, out int labelEnd, out int close, out var url))
                {
                    Flush();
                    Read(text, i + 1, labelEnd, style with { Link = url }, parts);
                    i = close + 1;
                    continue;
                }
                bool bold = c == '*' && i + 1 < end && text[i + 1] == '*';
                var mark = c switch
                {
                    '*' when bold => MessageMark.Bold,
                    '_' when i > start && i + 1 < end && char.IsLetterOrDigit(text[i - 1]) &&
                        char.IsLetterOrDigit(text[i + 1]) => MessageMark.None,
                    '*' or '_' => MessageMark.Italic,
                    '`' => MessageMark.Code,
                    _ => MessageMark.None
                };
                int size = bold ? 2 : 1;
                int stop;
                if (mark != MessageMark.None && (style.Marks & mark) == 0 &&
                    (stop = Find(text, i + size, end, text.AsSpan(i, size))) > i + size)
                {
                    Flush();
                    Read(text, i + size, stop, style with { Marks = style.Marks | mark }, parts);
                    i = stop + size;
                    continue;
                }
            }
            plain.Append(c);
            i++;
        }
        Flush();
    }

    private static bool TryLink(string text, int start, int end, out int labelEnd, out int close, out string? url)
    {
        close = -1;
        url = null;
        for (labelEnd = start + 1; labelEnd < end; labelEnd++)
        {
            if (text[labelEnd] == '\\') { labelEnd++; continue; }
            if (text[labelEnd] == '[') return false;
            if (text[labelEnd] == ']') break;
        }
        if (labelEnd == start + 1 || labelEnd + 1 >= end || text[labelEnd + 1] != '(') return false;
        int depth = 1;
        for (int i = labelEnd + 2; i < end; i++)
        {
            if (text[i] == '(') depth++;
            if (text[i] != ')' || --depth > 0) continue;
            close = i;
            url = text[(labelEnd + 2)..close];
            return MessageStyle.IsWebLink(url);
        }
        return false;
    }

    private static int Find(string text, int start, int end, ReadOnlySpan<char> marker)
    {
        for (int i = start; i <= end - marker.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text.AsSpan(i, marker.Length).SequenceEqual(marker)) return i;
        }
        return -1;
    }

    /// <summary>Encode rich text for storage. Each line is independently renderable.</summary>
    public static string Write(MessageText message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var output = new StringBuilder();
        bool first = true;
        foreach (var (text, style) in message.Runs)
        {
            int start = 0;
            while (start < text.Length)
            {
                int end = text.IndexOfAny(['\r','\n'], start);
                if (end < 0) end = text.Length;
                if (first && style.Marks.HasFlag(MessageMark.Quote)) output.Append("> ");
                if (end > start) WriteRun(output, text.AsSpan(start, end - start), style, first);
                first = end < text.Length;
                if (first)
                {
                    output.Append('\n');
                    if (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n') end++;
                }
                start = end + 1;
            }
        }
        return output.ToString();
    }

    private static bool Special(char c) => c is '*' or '_' or '`' or '[' or ']' or '\\' or '>' or '~';

    private static void WriteRun(StringBuilder output, ReadOnlySpan<char> text, MessageStyle style, bool first)
    {
        bool bold = style.Marks.HasFlag(MessageMark.Bold);
        bool italic = style.Marks.HasFlag(MessageMark.Italic);
        bool code = style.Marks.HasFlag(MessageMark.Code);
        if (style.Link != null) output.Append('[');
        if (bold) output.Append("**");
        char emphasis = bold || output.Length > 0 && output[^1] == '*' ? '_' : '*';
        if (italic) output.Append(emphasis);
        if (code) output.Append('`');
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '*' or '`' or '[' or ']' or '\\' ||
                (c == '_' && (italic || i == 0 || i == text.Length - 1 || !char.IsLetterOrDigit(text[i - 1]) || !char.IsLetterOrDigit(text[i + 1]))) ||
                (first && i == 0 && c is '>' or '~')) output.Append('\\');
            output.Append(c);
        }
        if (code) output.Append('`');
        if (italic) output.Append(emphasis);
        if (bold) output.Append("**");
        if (style.Link != null) output.Append("](").Append(style.Link).Append(')');
    }
}
