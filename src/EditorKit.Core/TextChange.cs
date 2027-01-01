namespace EditorKit.Core;

/// <summary>Half-open replacement in the original snapshot's coordinates.</summary>
public readonly record struct TextEdit(TextPoint Start, TextPoint End, string Text);

/// <summary>UTF-16 ranges before and after one replacement in a transaction.</summary>
public readonly record struct TextDelta(int OldStart, int OldLength, int NewStart, int NewLength);

/// <summary>One atomic transition between immutable snapshots.</summary>
public sealed class TextChange
{
    private readonly TextDelta[] deltas;

    internal TextChange(TextSnapshot before, TextSnapshot after, TextDelta[] deltas, int weight)
    {
        Before = before;
        After = after;
        this.deltas = deltas;
        Weight = weight;
    }

    internal int Weight { get; }
    internal SelectionHistory? Selections { get; private init; }
    internal TextChange WithSelections(SelectionHistory selections) =>
        new(Before, After, deltas, Weight) { Selections = selections };
    /// <summary>Immutable revision to which the edits were applied.</summary>
    public TextSnapshot Before { get; }
    /// <summary>Revision published after applying all edits.</summary>
    public TextSnapshot After { get; }
    /// <summary>Changed spans ordered by their original offsets. Unchanged gaps are not included.</summary>
    public ReadOnlySpan<TextDelta> Deltas => deltas;

    /// <summary>Start of the first changed span in Before.</summary>
    public TextPoint Start => Before.GetPoint(deltas[0].OldStart);
    /// <summary>Exclusive end of the final changed span in Before.</summary>
    public TextPoint OldEnd => Before.GetPoint(deltas[^1].OldStart + deltas[^1].OldLength, AnchorAffinity.After);
    /// <summary>Exclusive end of the final changed span in After.</summary>
    public TextPoint NewEnd => After.GetPoint(deltas[^1].NewStart + deltas[^1].NewLength, AnchorAffinity.After);

    /// <summary>Map a point in Before to After. Affinity resolves insertions or replacements at the point.</summary>
    public TextPoint Translate(TextPoint point, AnchorAffinity affinity = AnchorAffinity.Before)
    {
        int original = Before.GetOffset(point);
        // NewStart already includes the cumulative shift. In an inverse batch,
        // adjacent deletions become several insertions at the very same offset.
        int lo = 0, hi = deltas.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            var start = deltas[mid].OldStart;
            if (start < original || start == original && affinity == AnchorAffinity.After) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return After.GetPoint(original, affinity);
        var change = deltas[lo - 1];
        int tail = original - (change.OldStart + change.OldLength);
        int mapped = tail < 0 && affinity == AnchorAffinity.Before
            ? change.NewStart : change.NewStart + change.NewLength + Math.Max(0, tail);
        return After.GetPoint(mapped, affinity);
    }

    // A few localized edits share almost the whole tree. Hundreds of dispersed
    // carets can rewrite most leaves per keystroke: retain their payloads instead.
    internal sealed class HistoryEntry
    {
        private readonly TextDelta[] spans;
        private readonly SelectionHistory? selections;
        private readonly long beforeState, afterState;
        private readonly TextTree? before, after;
        private readonly string[]? removed, inserted;

        public HistoryEntry(TextChange change, string[]? replacements)
        {
            spans = change.deltas;
            selections = change.Selections;
            Weight = change.Weight;
            beforeState = change.Before.State;
            afterState = change.After.State;
            if (selections is null || spans.Length < 16)
            {
                before = change.Before.Root;
                after = change.After.Root;
                return;
            }

            removed = Array.ConvertAll(spans, d => change.Before.Root.Slice(d.OldStart, d.OldLength));
            inserted = replacements!;
            if (inserted.Length != spans.Length) Array.Resize(ref inserted, spans.Length);
        }

        public int Weight { get; }
        internal EditorDocument.HistoryGroup? Group { get; init; }
        public int RangeCount => selections is null ? 0 : selections.Before.Ranges.Length + selections.After.Ranges.Length;

        public TextChange Replay(TextSnapshot current, bool reverse)
        {
            var deltas = reverse
                ? Array.ConvertAll(spans, static d => new TextDelta(d.NewStart, d.NewLength, d.OldStart, d.OldLength))
                : spans;
            var root = (reverse ? before : after) ??
                current.Root.ReplaceBatch(deltas, (reverse ? removed : inserted)!, 0, spans.Length, 0);
            var snapshot = new TextSnapshot(current.Owner, root, current.Version + 1, reverse ? beforeState : afterState);
            return new(current, snapshot, deltas, Weight)
            {
                Selections = reverse && selections is not null
                    ? new(selections.Owner, selections.After, selections.Before) : selections
            };
        }
    }
}
