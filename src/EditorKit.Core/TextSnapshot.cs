using System.Globalization;

namespace EditorKit.Core;

/// <summary>Zero-based logical line and UTF-16 offset within that line.</summary>
public readonly record struct TextPoint(int Line, int Column) : IComparable<TextPoint>
{
    /// <summary>Order first by logical line, then by UTF-16 column.</summary>
    public int CompareTo(TextPoint other) =>
        Line == other.Line ? Column.CompareTo(other.Column) : Line.CompareTo(other.Line);
}

/// <summary>Which side of an ambiguous boundary a point should follow.</summary>
public enum AnchorAffinity
{
    /// <summary>Stay before an insertion or line break.</summary>
    Before,
    /// <summary>Move past an insertion or line break.</summary>
    After
}

/// <summary>Immutable text at a particular revision. Safe to read on a worker thread.</summary>
public sealed class TextSnapshot
{
    internal TextSnapshot(object owner, TextTree root, long version, long state)
    {
        Owner = owner;
        Root = root;
        Version = version;
        State = state;
    }

    internal object Owner { get; }
    internal int ProjectionDepth { get; init; }
    internal TextTree Root { get; }
    internal long State { get; }
    /// <summary>Revision number within this document. Compare snapshot identity across documents.</summary>
    public long Version { get; }
    /// <summary>Number of logical lines, including an empty final line after a line break.</summary>
    public int LineCount => Root.Breaks + 1;
    /// <summary>Total UTF-16 units, including all line endings.</summary>
    public int Length => Root.Length;
    /// <summary>Maximum logical line length in UTF-16 units, excluding line endings.</summary>
    public int LongestLine => Root.LongestLine;
    /// <summary>True when every UTF-16 unit is ASCII.</summary>
    public bool IsAscii => Root.IsAscii;
    /// <summary>Whether any logical line contains a tab.</summary>
    public bool ContainsTabs => Root.ContainsTabs;
    /// <summary>Insertion point after the last character.</summary>
    public TextPoint End => new(Root.Breaks, Root.Line(Root.Breaks).Width);

    private (int Start, int Width) Line(int index)
    {
        if ((uint)index >= LineCount) throw new ArgumentOutOfRangeException(nameof(index));
        return Root.Line(index);
    }

    /// <summary>UTF-16 length excluding the line terminator.</summary>
    public int GetLineLength(int line) => Line(line).Width;

    /// <summary>Read a zero-based logical line without its line terminator.</summary>
    public string GetLine(int line)
    {
        var (offset, width) = Line(line);
        return Root.Slice(offset, width);
    }

    /// <summary>Read only the specified UTF-16 range within a single line.</summary>
    public string GetLineSlice(int line, int start, int length)
    {
        var (offset, width) = Line(line);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, width - start);
        return Root.Slice(offset + start, length);
    }

    /// <summary>Convert a valid logical point to an absolute UTF-16 offset. Does not clamp.</summary>
    public int GetOffset(TextPoint point)
    {
        var (offset, width) = Line(point.Line);
        if ((uint)point.Column > width) throw new ArgumentOutOfRangeException(nameof(point));
        return offset + point.Column;
    }

    internal (int Start, int End) Range(TextPoint start, TextPoint end)
    {
        var (offset, width) = Line(start.Line);
        if ((uint)start.Column > width) throw new ArgumentOutOfRangeException(nameof(start));
        if (start.CompareTo(end) > 0) throw new ArgumentOutOfRangeException(nameof(end));
        if (start.Line != end.Line) return (offset + start.Column, GetOffset(end));
        if (end.Column > width) throw new ArgumentOutOfRangeException(nameof(end));
        return (offset + start.Column, offset + end.Column);
    }

    /// <summary>Offsets between CR and LF resolve to the chosen side of the line break.</summary>
    public TextPoint GetPoint(int offset, AnchorAffinity affinity = AnchorAffinity.Before)
    {
        if ((uint)offset > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        int line = Root.LineAt(offset);
        var (start, width) = Root.Line(line);
        if (offset <= start + width) return new(line, offset - start);
        return affinity == AnchorAffinity.Before ? new(line, width) : new(line + 1, 0);
    }

    /// <summary>Materialize the full text. Prefer slices for interactive work on large documents.</summary>
    public string GetText() => Root.Slice(0, Length);

    /// <summary>Copy exactly destination.Length UTF-16 units from an absolute offset, including line endings.</summary>
    public void CopyTo(int offset, Span<char> destination)
    {
        if ((uint)offset > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (destination.Length > Length - offset) throw new ArgumentOutOfRangeException(nameof(destination));
        if (!destination.IsEmpty) Root.CopyTo(offset, destination);
    }

    /// <summary>Read the half-open range, preserving the original line endings.</summary>
    public string GetText(TextPoint start, TextPoint end)
    {
        var (from, to) = Range(start, end);
        return Root.Slice(from, to - from);
    }

    /// <summary>Stream the snapshot to a caller-owned writer without flattening it.</summary>
    public void WriteTo(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Root.WriteTo(writer);
    }

    /// <summary>Clamp a caret to a valid line and a text-element boundary.</summary>
    public TextPoint Clamp(TextPoint point, bool forward = false)
    {
        int line = Math.Clamp(point.Line, 0, LineCount - 1);
        var (offset, length) = Root.Line(line);
        int column = Math.Clamp(point.Column, 0, length);
        if (Root.IsAscii || column == 0 || column == length) return new(line, column);

        // Start at a known base character, not in the middle of a cluster. Escalate
        // to the full line for long clusters or scripts without a nearby restart.
        const int radius = 64;
        int start = Math.Max(0, column - radius);
        int end = column + Math.Min(length - column, radius);
        Span<char> window = stackalloc char[radius * 2];
        var sample = window[..(end - start)];
        Root.CopyTo(offset + start, sample);
        int local = column - start;
        if (char.IsAscii(sample[local - 1]) && char.IsAscii(sample[local])) return new(line, column);

        int first = start == 0 ? 0 : sample[..local].IndexOfAnyInRange('\0', '\x7f');
        if (first >= 0)
        {
            int index = first;
            while (index < local)
            {
                int next = index + StringInfo.GetNextTextElementLength(sample[index..]);
                if (next == local) return new(line, column);
                if (next > local)
                {
                    if (start > 0 && index == first || end < length && next == sample.Length) break;
                    return new(line, start + (forward ? next : index));
                }
                index = next;
            }
        }

        var starts = StringInfo.ParseCombiningCharacters(GetLine(line));
        int i = Array.BinarySearch(starts, column);
        if (i >= 0) return new(line, column);
        i = forward ? ~i : ~i - 1;
        return new(line, i == starts.Length ? length : starts[i]);
    }
}
