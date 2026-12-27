using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace EditorKit.Core;

/// <summary>A directional range. Equal endpoints represent an insertion point.</summary>
public readonly record struct EditorSelection(TextPoint Anchor, TextPoint Caret)
{
    /// <summary>Place a caret without selecting text.</summary>
    public EditorSelection(TextPoint caret) : this(caret, caret) { }

    /// <summary>True when there is no selected text.</summary>
    public bool IsEmpty => Anchor == Caret;
    /// <summary>True when the active end precedes the anchor.</summary>
    public bool IsReversed => Caret.CompareTo(Anchor) < 0;
    /// <summary>First included position regardless of direction.</summary>
    public TextPoint Start => IsReversed ? Caret : Anchor;
    /// <summary>Exclusive end regardless of direction.</summary>
    public TextPoint End => IsReversed ? Anchor : Caret;

    internal EditorSelection MoveTo(TextPoint target, bool extend) => new(extend ? Anchor : target, target);
}

// Arrays are owned by the set after Normalize. Never borrow the caller's storage.
internal readonly record struct SelectionSet(ImmutableArray<EditorSelection> Ranges, int Primary)
{
    public static SelectionSet Single(EditorSelection range) => new([range], 0);

    public static SelectionSet Normalize(EditorSelection[] ranges, int primary)
    {
        var active = ranges[primary];
        for (int i = 1; i < ranges.Length; i++)
        {
            if (Compare(ranges[i - 1], ranges[i]) <= 0) continue;
            Array.Sort(ranges, Compare);
            break;
        }

        int count = 0;
        foreach (var range in ranges)
        {
            bool isPrimary = range == active;
            if (count == 0 || Separate(ranges[count - 1], range))
            {
                if (isPrimary) primary = count;
                ranges[count++] = range;
                continue;
            }

            var previous = ranges[count - 1];
            if (isPrimary) primary = count - 1;
            var end = previous.End.CompareTo(range.End) >= 0 ? previous.End : range.End;
            bool reverse = isPrimary && !range.IsEmpty ? range.IsReversed : previous.IsReversed;
            ranges[count - 1] = reverse ? new(end, previous.Start) : new(previous.Start, end);
        }
        if (count != ranges.Length) Array.Resize(ref ranges, count);
        return new(ImmutableCollectionsMarshal.AsImmutableArray(ranges), primary);

        static int Compare(EditorSelection left, EditorSelection right)
        {
            int order = left.Start.CompareTo(right.Start);
            return order != 0 ? order : right.End.CompareTo(left.End);
        }

        static bool Separate(EditorSelection left, EditorSelection right)
        {
            int gap = left.End.CompareTo(right.Start);
            return gap < 0 || gap == 0 && !left.IsEmpty && !right.IsEmpty;
        }
    }

    public SelectionSet Translate(TextChange change)
    {
        var mapped = new EditorSelection[Ranges.Length];
        for (int i = 0; i < mapped.Length; i++)
        {
            var range = Ranges[i];
            var caret = Map(range.Caret);
            mapped[i] = new(range.IsEmpty ? caret : Map(range.Anchor), caret);
        }
        return Normalize(mapped, Primary);

        TextPoint Map(TextPoint point) => change.After.Clamp(change.Translate(point));
    }
}

// The identity token is deliberately not a reference to a view or session.
internal sealed record SelectionHistory(object Owner, SelectionSet Before, SelectionSet After);
