using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>Immutable diagnostic lookup for one analyzed snapshot. Safe to prepare on a worker.</summary>
public sealed class DiagnosticIndex
{
    private readonly int[] lastCovered;

    /// <summary>Keep valid spans in source order. Equal starts retain the provider's order.</summary>
    public DiagnosticIndex(TextSnapshot snapshot, ImmutableArray<Diagnostic> diagnostics,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        Snapshot = snapshot;
        Items = diagnostics.IsDefault ? [] : diagnostics;
        int previous = -1;
        for (int i = 0; i < Items.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = Items[i];
            if (!Valid(item) || item.Span.Start < previous)
            {
                Items = [.. Items.Where(Valid).OrderBy(d => d.Span.Start)];
                break;
            }
            previous = item.Span.Start;
        }

        // Ends can go backwards for nested problems. Prefix maxima are monotonic,
        // and a zero-width diagnostic owns its exact insertion point, even at EOF.
        lastCovered = new int[Items.Length];
        int last = -1;
        for (int i = 0; i < Items.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var span = Items[i].Span;
            if (HighestSeverity is null || Items[i].Severity < HighestSeverity)
                HighestSeverity = Items[i].Severity;
            last = Math.Max(last, span.Length == 0 ? span.Start : span.End - 1);
            lastCovered[i] = last;
        }

        bool Valid(Diagnostic? item) =>
            item is not null && !string.IsNullOrEmpty(item.Message) && item.Span.Fits(snapshot.Length);
    }

    /// <summary>The only revision these offsets describe.</summary>
    public TextSnapshot Snapshot { get; }

    /// <summary>Ordered diagnostics, excluding out-of-bounds spans.</summary>
    public ImmutableArray<Diagnostic> Items { get; }

    /// <summary>Highest severity in this revision, or null for an empty set.</summary>
    public DiagnosticSeverity? HighestSeverity { get; }

    /// <summary>First candidate for a visible interval, or the item count. Stop when starts pass the interval.</summary>
    public int FirstCandidate(int offset)
    {
        int lo = 0, hi = lastCovered.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (lastCovered[mid] < offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>First problem covering the position, or null in a gap.</summary>
    public Diagnostic? At(int offset)
    {
        int index = FirstCandidate(offset);
        return index < Items.Length && Items[index].Span.Start <= offset ? Items[index] : null;
    }

    /// <summary>Indices of issues starting on a logical line. Primary is the first most severe item, or -1.</summary>
    public (int First, int Count, int Primary) OnLine(int line)
    {
        int first = LowerBound(Snapshot.GetOffset(new(line, 0)));
        int end = line + 1 < Snapshot.LineCount ? LowerBound(Snapshot.GetOffset(new(line + 1, 0))) : Items.Length;
        if (first == end) return (first, 0, -1);
        int primary = first;
        for (int i = first + 1; i < end && Items[primary].Severity != DiagnosticSeverity.Error; i++)
            if (Items[i].Severity < Items[primary].Severity) primary = i;
        return (first, end - first, primary);
    }

    /// <summary>Navigate from an active item, or from a caret offset when no item is active.
    /// Wraps in either direction. Returns -1 if there are no problems.</summary>
    public int Navigate(int offset, bool backwards = false, int currentIndex = -1)
    {
        if (Items.IsEmpty) return -1;
        if ((uint)currentIndex < Items.Length)
            return (currentIndex + (backwards ? Items.Length - 1 : 1)) % Items.Length;
        int index = LowerBound(offset);
        if (backwards) return index == 0 ? Items.Length - 1 : index - 1;
        return index == Items.Length ? 0 : index;
    }

    private int LowerBound(int offset)
    {
        int lo = 0, hi = Items.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Items[mid].Span.Start < offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
