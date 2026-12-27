namespace EditorKit.Core;

/// <summary>An absolute source range replaced in a virtual snapshot. A hole belongs to the host
/// (for example an interpolation); even a replacement of the entire hole is forbidden.</summary>
public readonly record struct ProjectionChange(TextSpan Source, string Text, bool IsHole = false);

/// <summary>A reversible view of a region of a single host revision. Positions are UTF-16 offsets.
/// A decoded escape is atomic. A zero-width substitution has no unique inverse at its join.</summary>
public sealed class TextProjection
{
    private readonly record struct Change(TextSpan Outer, TextSpan Inner);
    private readonly Change[] changes;
    private readonly TextSpan[] holes;

    /// <summary>Project a contiguous region. Optional changes must be ordered, disjoint and in host coordinates.</summary>
    public TextProjection(TextSnapshot host, TextSpan region, params ReadOnlySpan<ProjectionChange> substitutions)
    {
        if (!region.IsEditableIn(host)) throw new ArgumentOutOfRangeException(nameof(region));
        Host = host;
        Region = region;
        var tree = host.Root.Subtree(region.Start, region.Length);
        changes = new Change[substitutions.Length];
        var blocked = new List<TextSpan>();
        if (!substitutions.IsEmpty)
        {
            var edits = new string[substitutions.Length];
            var deltas = new TextDelta[edits.Length];
            int previous = region.Start, shift = 0;
            for (int i = 0; i < substitutions.Length; i++)
            {
                var (span, text, hole) = substitutions[i];
                if (text is null || span.Start < previous || span.Length <= 0 ||
                    !span.Fits(region.End) || !span.IsEditableIn(host))
                    throw new ArgumentException("Invalid or overlapping substitution.", nameof(substitutions));
                int start = span.Start - region.Start;
                var inner = new TextSpan(checked(start + shift), text.Length);
                changes[i] = new(span, inner);
                if (hole || text.Length == 0) blocked.Add(inner);
                deltas[i] = new(start, span.Length, inner.Start, inner.Length);
                edits[i] = text;
                shift = checked(shift + text.Length - span.Length);
                previous = span.End;
            }
            tree = tree.ReplaceBatch(deltas, edits, 0, edits.Length, 0);
        }
        holes = blocked.ToArray();
        Content = new TextSnapshot(new object(), tree, host.Version, 0) { ProjectionDepth = host.ProjectionDepth + 1 };
    }

    /// <summary>The exact source revision. Never apply projected changes to another snapshot.</summary>
    public TextSnapshot Host { get; }
    /// <summary>Original range, excluding the language delimiters.</summary>
    public TextSpan Region { get; }
    /// <summary>Virtual input for the embedded provider. No reference to the host document or its history.</summary>
    public TextSnapshot Content { get; }

    /// <summary>Map a host caret into the virtual text. Both ends of a literal are insertion points.</summary>
    public bool TryToContent(int offset, out int position)
    {
        position = 0;
        if (offset < Region.Start || offset > Region.End) return false;
        int index = Preceding(offset, outer: true);
        if (index < 0) position = offset - Region.Start;
        else
        {
            var (source, target) = changes[index];
            if (offset == source.Start) position = target.Start;
            else if (offset < source.End) return false;
            else position = target.End + (offset - source.End);
        }
        return TryOffset(position, out var restored) && restored == offset;
    }

    /// <summary>Translate a virtual range. Reject split escapes, ambiguous joins and all edits through holes.</summary>
    public bool TryToHost(TextSpan span, out TextSpan mapped)
    {
        mapped = default;
        if (!span.Fits(Content.Length) || !TryOffset(span.Start, out int start) || !TryOffset(span.End, out int end))
            return false;
        if (holes.Length > 0)
        {
            int i = FirstHole(span.Start);
            if (i < holes.Length && holes[i].Start < span.End) return false;
        }
        mapped = new(start, end - start);
        return true;
    }

    private bool TryOffset(int offset, out int mapped)
    {
        mapped = Region.Start + offset;
        int i = Preceding(offset, outer: false);
        if (i < 0) return true;
        var (source, target) = changes[i];
        if (offset == target.Start)
        {
            if (target.Length == 0 || i > 0 && changes[i - 1].Inner == new TextSpan(offset, 0)) return false;
            mapped = source.Start;
            return true;
        }
        if (offset < target.End) return false;
        mapped = source.End + (offset - target.End);
        return true;
    }

    private int Preceding(int offset, bool outer)
    {
        int lo = 0, hi = changes.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            var change = changes[mid];
            if ((outer ? change.Outer : change.Inner).Start <= offset) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    private int FirstHole(int offset)
    {
        int lo = 0, hi = holes.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (holes[mid].End <= offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    // Read-only decorations may be split, unlike replacements.
    internal IEnumerable<TextSpan> Fragments(TextSpan span)
    {
        if (!span.Fits(Content.Length)) yield break;
        int start = span.Start;
        for (int i = FirstHole(start); i < holes.Length && holes[i].Start < span.End; i++)
        {
            var hole = holes[i];
            if (hole.Start > start && TryFragment(start, hole.Start, out var piece))
                yield return piece;
            start = hole.End;
        }
        if (start < span.End && TryFragment(start, span.End, out var last)) yield return last;
    }

    private bool TryFragment(int start, int end, out TextSpan fragment)
    {
        // There can be multiple consecutive line continuations at the same
        // virtual offset. Draw up to the first and resume past the last.
        fragment = default;
        if (!TryOffset(start, out int left))
        {
            int i = Preceding(start, outer: false);
            if (changes[i].Inner.Start != start) return false;
            left = changes[i].Inner.Length == 0 ? changes[i].Outer.End : changes[i].Outer.Start;
        }
        if (!TryOffset(end, out int right))
        {
            int i = Preceding(end, outer: false);
            if (changes[i].Inner.Start != end) return false;
            while (i > 0 && changes[i - 1].Inner.Start == end) i--;
            right = changes[i].Outer.Start;
        }
        fragment = new(left, right - left);
        return right > left;
    }
}
