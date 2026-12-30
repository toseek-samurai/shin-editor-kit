using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>Inline marks and the line-level quote mark of a short message.</summary>
[Flags]
public enum MessageMark
{
    /// <summary>Unformatted text.</summary>
    None = 0,
    /// <summary>Strong emphasis.</summary>
    Bold = 1,
    /// <summary>Emphasis.</summary>
    Italic = 2,
    /// <summary>Literal code.</summary>
    Code = 4,
    /// <summary>A quoted line.</summary>
    Quote = 8
}

/// <summary>Formatting at an insertion point. Links are inert HTTP(S) metadata, never actions.</summary>
public readonly record struct MessageStyle(MessageMark Marks = MessageMark.None, string? Link = null)
{
    /// <summary>Check a link before constructing a run. No network access.</summary>
    public static bool IsWebLink(string? value) =>
        !string.IsNullOrEmpty(value) && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
        Balanced(value) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.Host.Length != 0 && uri.UserInfo.Length == 0;

    private static bool Balanced(string url)
    {
        int depth = 0;
        foreach (char c in url)
        {
            if (c == '(') depth++;
            if (c == ')' && --depth < 0) return false;
        }
        return depth == 0;
    }
}

/// <summary>A run of visible text, not markup.</summary>
public readonly record struct MessageRun(string Text, MessageStyle Style = default);

/// <summary>
/// An immutable short-message value, independent of any UI framework or wire format.
/// Offsets refer to UTF-16 positions in visible text. Runs are nonempty and adjacent
/// runs with identical styling are coalesced.
/// </summary>
public sealed class MessageText
{
    /// <summary>The empty message.</summary>
    public static MessageText Empty { get; } = new(Array.Empty<MessageRun>());

    /// <summary>Create a single literal run.</summary>
    public MessageText(string text, MessageStyle style = default) : this([new MessageRun(text, style)]) { }

    /// <summary>Combine text runs. Invalid link schemes are rejected.</summary>
    public MessageText(IEnumerable<MessageRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var parts = ImmutableArray.CreateBuilder<MessageRun>();
        var content = new System.Text.StringBuilder();
        int start = 0;
        MessageStyle last = default;
        foreach (var run in runs)
        {
            if (string.IsNullOrEmpty(run.Text)) continue;
            if (run.Style.Link is { } link && !MessageStyle.IsWebLink(link))
                throw new ArgumentException("Expected an absolute HTTP or HTTPS address without credentials.", nameof(runs));
            if (run.Style != last && content.Length != start)
            {
                parts.Add(new(content.ToString(start, content.Length - start), last));
                start = content.Length;
            }
            last = run.Style;
            content.Append(run.Text);
        }
        Text = content.ToString();
        if (Text.Length > start) parts.Add(new(Text[start..], last));
        Runs = parts.ToImmutable();
    }

    /// <summary>Visible text, including line breaks.</summary>
    public string Text { get; }
    /// <summary>Styles in display order.</summary>
    public ImmutableArray<MessageRun> Runs { get; }

    /// <summary>Return the common formatting of a selection or typing style at a caret.</summary>
    public MessageStyle StyleAt(int start, int length = 0)
    {
        Validate(start, length);
        int end = start + length;
        if (length == 0)
        {
            if (start == 0 || Text[start - 1] == '\n') return default;
            start--;
        }
        MessageStyle? shared = null;
        int offset = 0;
        foreach (var run in Runs)
        {
            int next = offset + run.Text.Length;
            if (next > start && !run.Text.AsSpan(Math.Max(0, start - offset),
                Math.Min(end, next) - Math.Max(start, offset)).Trim('\n').IsEmpty)
                shared = shared is { } prior
                    ? new(prior.Marks & run.Style.Marks, prior.Link == run.Style.Link ? prior.Link : null)
                    : run.Style;
            if (next >= end) break;
            offset = next;
        }
        var style = shared ?? default;
        // A caret after a link does not extend the hyperlink into the next word.
        return length == 0 && style.Link != null && !InsideLink(end, style.Link) ? style with { Link = null } : style;
    }

    private bool InsideLink(int at, string link)
    {
        int offset = 0;
        foreach (var run in Runs)
        {
            offset += run.Text.Length;
            if (at < offset) return run.Style.Link == link;
        }
        return false;
    }

    /// <summary>Replace a visible range with another message, preserving surrounding runs.</summary>
    public MessageText Replace(int start, int length, MessageText replacement)
    {
        Validate(start, length);
        ArgumentNullException.ThrowIfNull(replacement);
        return new(Slice(0, start).Concat(replacement.Runs).Concat(Slice(start + length, Text.Length)));
    }

    /// <summary>Change just the selected marks, preserving all unrelated formatting.</summary>
    public MessageText Format(int start, int length, Func<MessageStyle, MessageStyle> transform)
    {
        Validate(start, length);
        ArgumentNullException.ThrowIfNull(transform);
        int end = start + length;
        var middle = Slice(start, end).Select(run => run with { Style = transform(run.Style) });
        return new(Slice(0, start).Concat(middle).Concat(Slice(end, Text.Length)));
    }

    private IEnumerable<MessageRun> Slice(int start, int end)
    {
        int offset = 0;
        foreach (var run in Runs)
        {
            if (offset >= end) yield break;
            int next = offset + run.Text.Length;
            if (next > start)
                yield return new(run.Text[(Math.Max(0, start - offset))..Math.Min(run.Text.Length, end - offset)], run.Style);
            offset = next;
        }
    }

    private void Validate(int start, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        if (length < 0 || length > Text.Length - start) throw new ArgumentOutOfRangeException(nameof(length));
        if (SplitsPair(start) || SplitsPair(start + length))
            throw new ArgumentException("The selection splits a Unicode surrogate pair.");
    }

    private bool SplitsPair(int offset) => offset > 0 && offset < Text.Length && char.IsSurrogatePair(Text, offset - 1);
}
