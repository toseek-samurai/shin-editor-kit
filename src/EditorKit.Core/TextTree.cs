namespace EditorKit.Core;

// Persistent AVL rope. Leaves own bounded strings, so a small surviving fragment
// cannot keep a deleted file alive. Branch summaries cover the join as well.
internal sealed class TextTree
{
    private const int Chunk = 512;
    private static readonly TextTree Empty = new("");
    private readonly TextTree? left;
    private readonly TextTree? right;
    private readonly string? text;
    private readonly int[]? breakEnds;
    private readonly int height;
    private readonly bool startsLf;
    private readonly bool endsCr;
    private readonly int prefix;
    private readonly int suffix;

    public int Length { get; }
    public int Breaks { get; }
    public int LongestLine { get; }
    public bool IsAscii { get; }
    public bool ContainsTabs { get; }

    private TextTree(string value)
    {
        text = value;
        Length = value.Length;
        height = 1;
        startsLf = value.StartsWith('\n');
        endsCr = value.EndsWith('\r');
        IsAscii = System.Text.Ascii.IsValid(value);
        ContainsTabs = value.Contains('\t');
        int capacity = value.AsSpan().Count('\n') + value.AsSpan().Count('\r');
        var start = 0;
        if (capacity != 0)
        {
            breakEnds = new int[capacity];
            while (start < value.Length)
            {
                int width = value.AsSpan(start).IndexOfAny('\r', '\n');
                if (width < 0) break;
                if (start == 0) prefix = width;
                LongestLine = Math.Max(LongestLine, width);
                start += width + 1;
                if (value[start - 1] == '\r' && start < Length && value[start] == '\n') start++;
                breakEnds[Breaks++] = start;
            }
        }
        suffix = Length - start;
        if (Breaks == 0) prefix = Length;
        LongestLine = Math.Max(LongestLine, suffix);
    }

    private TextTree(TextTree a, TextTree b)
    {
        left = a;
        right = b;
        height = 1 + Math.Max(a.height, b.height);
        Length = checked(a.Length + b.Length);
        startsLf = a.startsLf;
        endsCr = b.endsCr;
        IsAscii = a.IsAscii && b.IsAscii;
        ContainsTabs = a.ContainsTabs || b.ContainsTabs;
        Breaks = LeftBreaks + b.Breaks;
        prefix = a.Breaks == 0 ? a.Length + b.prefix : a.prefix;
        suffix = b.Breaks == 0 ? a.suffix + b.Length : b.suffix;
        LongestLine = Math.Max(a.suffix + b.prefix, Math.Max(a.LongestLine, b.LongestLine));
    }

    // A CR at the end of the left subtree followed by LF on the right
    // counts only at the end of the LF, even after a rotation or a deletion.
    private int LeftBreaks => left!.Breaks - (left.endsCr && right!.startsLf ? 1 : 0);

    public static TextTree From(string value) =>
        value.Length == 0 ? Empty : value.Length <= Chunk ? new(value) : Build(value);

    internal static TextTree ReadFrom(TextReader reader, int maximumLength, CancellationToken token)
    {
        var root = Empty;
        var buffer = new char[Chunk * 32];
        int filled = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int remaining = maximumLength - root.Length - filled;
            int count = reader.Read(buffer.AsSpan(filled, (int)Math.Min(buffer.Length - filled, 1L + remaining)));
            token.ThrowIfCancellationRequested();
            if (count > remaining) throw new InvalidDataException("Document length limit exceeded.");
            filled += count;
            if (filled == buffer.Length || count == 0)
            {
                if (filled > 0) root = Join(root, Build(buffer.AsSpan(0, filled)));
                filled = 0;
            }
            if (count == 0) return root;
        }
    }

    private static TextTree Build(ReadOnlySpan<char> value)
    {
        if (value.Length <= Chunk) return new(new string(value));
        var half = value.Length / 2;
        return new(Build(value[..half]), Build(value[half..]));
    }

    public (int Start, int Width) Line(int line)
    {
        if (line == 0) return (0, prefix);
        if (line == Breaks) return (Length - suffix, suffix);
        if (text is not null)
        {
            var start = breakEnds![line - 1];
            var end = breakEnds[line];
            var width = text[end - 2] == '\r' && text[end - 1] == '\n' ? 2 : 1;
            return (start, end - width - start);
        }

        var count = LeftBreaks;
        if (line > count)
        {
            var result = right!.Line(line - count);
            return (left!.Length + result.Start, result.Width);
        }
        if (line < left!.Breaks) return left.Line(line);
        // The only logical line spanning both children.
        return (left.Length - left.suffix, left.suffix + right!.prefix);
    }

    public int LineAt(int offset)
    {
        if (offset <= prefix) return 0;
        if (offset >= Length - suffix) return Breaks;
        if (text is null)
            return offset < left!.Length ? left.LineAt(offset) : LeftBreaks + right!.LineAt(offset - left.Length);
        int index = Array.BinarySearch(breakEnds!, 0, Breaks, offset);
        return index < 0 ? ~index : index + 1;
    }

    public TextTree Subtree(int start, int length) => Prefix(start + length).Suffix(start);

    public string Slice(int start, int length)
    {
        if (length == 0) return "";
        if (text is not null) return text.Substring(start, length);
        if (start >= left!.Length) return right!.Slice(start - left.Length, length);
        if (start + length <= left.Length) return left.Slice(start, length);
        return string.Create(length, (Tree: this, Start: start),
            static (span, state) => state.Tree.CopyTo(state.Start, span));
    }

    public void CopyTo(int start, Span<char> destination)
    {
        if (text is not null)
        {
            text.AsSpan(start, destination.Length).CopyTo(destination);
            return;
        }
        int count = Math.Clamp(left!.Length - start, 0, destination.Length);
        if (count > 0) left.CopyTo(start, destination[..count]);
        if (count < destination.Length) right!.CopyTo(start + count - left.Length, destination[count..]);
    }

    public void WriteTo(TextWriter writer)
    {
        if (text is not null) writer.Write(text);
        else
        {
            left!.WriteTo(writer);
            right!.WriteTo(writer);
        }
    }

    public TextTree Replace(int start, int removed, string value)
    {
        if (start == 0 && removed == Length) return From(value);
        if (text is not null)
        {
            if (value.Length <= 2 * Chunk)
            {
                var updated = string.Concat(text.AsSpan(0, start), value, text.AsSpan(start + removed));
                return updated.Length <= Chunk * 2 ? new(updated) : From(updated);
            }
        }
        else
        {
            if (start + removed <= left!.Length)
                return Join(left.Replace(start, removed, value), right!);
            if (start >= left.Length)
                return Join(left, right!.Replace(start - left.Length, removed, value));
        }

        return Join(Join(Prefix(start), From(value)), Suffix(start + removed));
    }

    // Partition the original coordinates, sharing untouched subtrees. A block indent
    // can touch every line, but each leaf needs to be written only once.
    public TextTree ReplaceBatch(TextDelta[] ranges, string[] edits, int first, int end, int origin)
    {
        if (first == end) return this;
        if (end == first + 1)
            return Replace(ranges[first].OldStart - origin, ranges[first].OldLength, edits[first]);
        if (text is not null)
        {
            int length = text.Length;
            for (int i = first; i < end; i++)
                length = checked(length - ranges[i].OldLength + ranges[i].NewLength);
            string result = string.Create(length, (text, ranges, edits, first, end, origin), static (output, batch) =>
            {
                int source = 0;
                for (int i = batch.first; i < batch.end; i++)
                {
                    var delta = batch.ranges[i];
                    int start = delta.OldStart - batch.origin;
                    batch.text.AsSpan(source, start - source).CopyTo(output);
                    output = output[(start - source)..];
                    batch.edits[i].AsSpan().CopyTo(output);
                    output = output[delta.NewLength..];
                    source = start + delta.OldLength;
                }
                batch.text.AsSpan(source).CopyTo(output);
            });
            return From(result);
        }

        int boundary = origin + left!.Length;
        int split = first;
        while (split < end && ranges[split].OldStart < boundary) split++;
        // Only one non-overlapping edit can straddle this boundary. Apply it last,
        // translating its offset by the size change of the preceding edits.
        bool crossing = split > first && ranges[split - 1].OldStart + ranges[split - 1].OldLength > boundary;
        var a = left.ReplaceBatch(ranges, edits, first, crossing ? split - 1 : split, origin);
        var b = right!.ReplaceBatch(ranges, edits, split, end, boundary);
        var joined = Join(a, b);
        if (!crossing) return joined;
        var across = ranges[split - 1];
        int translated = across.OldStart - origin + (a.Length - left.Length);
        return joined.Replace(translated, across.OldLength, edits[split - 1]);
    }

    private TextTree Prefix(int end)
    {
        if (end == 0) return Empty;
        if (end == Length) return this;
        if (text is not null) return new(text[..end]);
        return end <= left!.Length ? left.Prefix(end) : Join(left, right!.Prefix(end - left.Length));
    }

    private TextTree Suffix(int start)
    {
        if (start == 0) return this;
        if (start == Length) return Empty;
        if (text is not null) return new(text[start..]);
        return start >= left!.Length ? right!.Suffix(start - left.Length) : Join(left.Suffix(start), right!);
    }

    private static TextTree Join(TextTree a, TextTree b)
    {
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        if (a.height > b.height + 1) return Balance(a.left!, Join(a.right!, b));
        if (b.height > a.height + 1) return Balance(Join(a, b.left!), b.right!);
        if (a.text is not null && b.text is not null && a.Length + b.Length <= Chunk)
            return new(a.text + b.text);
        return new(a, b);
    }

    // Join changes one spine only, so at most a single or double rotation is needed here.
    private static TextTree Balance(TextTree a, TextTree b)
    {
        if (a.height > b.height + 1)
        {
            var pivot = a.right!;
            return a.left!.height >= pivot.height
                ? new(a.left, new(pivot, b))
                : new(new(a.left, pivot.left!), new(pivot.right!, b));
        }
        if (b.height > a.height + 1)
        {
            var pivot = b.left!;
            return b.right!.height >= pivot.height
                ? new(new(a, pivot), b.right)
                : new(new(a, pivot.left!), new(pivot.right!, b.right));
        }
        return new(a, b);
    }
}
