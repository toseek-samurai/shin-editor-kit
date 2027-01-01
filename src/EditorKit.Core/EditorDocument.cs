namespace EditorKit.Core;

/// <summary>One writer owns the document and history. Workers read immutable snapshots.</summary>
public sealed partial class EditorDocument
{
    private const int HistoryLimit = 512;
    private const int HistoryRanges = 262_144;
    internal const int HistoryCharacters = 2 * 1024 * 1024;
    private readonly LinkedList<TextChange.HistoryEntry> undo = new();
    private readonly Stack<TextChange.HistoryEntry> redo = new();
    private TextSnapshot current;
    private long savedState;
    private long lastSaveVersion;
    private int historySize;
    private int historyRanges;
    private bool publishing;

    /// <summary>Create an editable document with the given saved contents and an empty undo stack.</summary>
    public EditorDocument(string text = "") : this(new TextSnapshot(new object(),
        TextTree.From(text ?? throw new ArgumentNullException(nameof(text))), 0, 0))
    {
    }

    /// <summary>Build a saved document from a caller-owned reader on a worker, without a file-sized string.
    /// The bound counts UTF-16 units. Reads at most one extra unit to detect overflow.
    /// Cancellation is checked between synchronous reads. No partial document is returned.</summary>
    /// <exception cref="InvalidDataException">The input exceeds maximumLength.</exception>
    public static EditorDocument ReadFrom(TextReader reader, int maximumLength, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumLength);
        var root = TextTree.ReadFrom(reader, maximumLength, cancellationToken);
        return new EditorDocument(new TextSnapshot(new object(), root, 0, 0));
    }

    private EditorDocument(TextSnapshot initial)
    {
        current = initial;
        savedState = initial.State;
        NewLine = current.LineCount == 1 ? "\n"
            : current.GetText(new(0, current.GetLineLength(0)), new(1, 0));
    }

    /// <summary>Expose a revision to any editor host without copying text or retaining the live document.</summary>
    public static EditorDocument ReadOnly(TextSnapshot snapshot) =>
        new(snapshot ?? throw new ArgumentNullException(nameof(snapshot))) { IsReadOnly = true };

    /// <summary>Immutable current revision. Capture once before handing text to a worker.</summary>
    public TextSnapshot Snapshot => Volatile.Read(ref current);
    /// <summary>True for a pinned revision. Direct writes to a read-only document throw.</summary>
    public bool IsReadOnly { get; private init; }
    /// <summary>Number of logical lines, including an empty final line after a line break.</summary>
    public int LineCount => Snapshot.LineCount;
    /// <summary>Total UTF-16 units, including all line endings.</summary>
    public int Length => Snapshot.Length;
    /// <summary>Maximum logical line length in UTF-16 units, excluding line endings.</summary>
    public int LongestLine => Snapshot.LongestLine;
    /// <summary>Revision number within this document. Compare snapshot identity across documents.</summary>
    public long Version => Snapshot.Version;
    /// <summary>First line ending in the initial text, or LF for a single-line document.</summary>
    public string NewLine { get; }
    /// <summary>Whether a retained transaction can be undone.</summary>
    public bool CanUndo => Ready(reverse: true);
    /// <summary>Whether an undone transaction can be replayed.</summary>
    public bool CanRedo => Ready(reverse: false);
    /// <summary>Whether the current history state differs from the last saved state.</summary>
    public bool IsModified => Snapshot.State != savedState;
    /// <summary>Insertion point after the last character.</summary>
    public TextPoint End => Snapshot.End;
    /// <summary>Raised once per transaction on the writer thread. Do not edit during notification.</summary>
    public event Action<TextChange>? Changed;

    /// <summary>Read a zero-based logical line without its line terminator.</summary>
    public string GetLine(int line) => Snapshot.GetLine(line);
    /// <summary>UTF-16 length excluding the line terminator.</summary>
    public int GetLineLength(int line) => Snapshot.GetLineLength(line);
    /// <summary>Read only the specified UTF-16 range within a single line.</summary>
    public string GetLineSlice(int line, int start, int length) => Snapshot.GetLineSlice(line, start, length);
    /// <summary>Materialize the full text. Prefer slices for interactive work on large documents.</summary>
    public string GetText() => Snapshot.GetText();
    /// <summary>Read the half-open range, preserving the original line endings.</summary>
    public string GetText(TextPoint start, TextPoint end) => Snapshot.GetText(start, end);
    /// <summary>Clamp to an existing line and grapheme boundary; forward chooses the next boundary.</summary>
    public TextPoint Clamp(TextPoint point, bool forward = false) => Snapshot.Clamp(point, forward);

    /// <summary>Record the revision actually saved. An older completion cannot supersede a newer one.</summary>
    public bool MarkSaved(TextSnapshot saved)
    {
        EnsureWritable();
        ArgumentNullException.ThrowIfNull(saved);
        if (saved.Owner != current.Owner)
            throw new ArgumentException("The snapshot belongs to another document.", nameof(saved));
        if (saved.Version < lastSaveVersion) return false;
        savedState = saved.State;
        lastSaveVersion = saved.Version;
        return true;
    }

    /// <summary>Replace a half-open range and return the insertion point after the change.</summary>
    public TextPoint Replace(TextPoint start, TextPoint end, string text) =>
        ApplyEdits(Snapshot, new TextEdit(start, end, text))?.NewEnd ?? end;

    /// <summary>
    /// Accept non-overlapping ranges in any order, all relative to the supplied snapshot.
    /// A transaction publishes once, or leaves both text and history unchanged.
    /// </summary>
    public TextChange? ApplyEdits(TextSnapshot basis, params ReadOnlySpan<TextEdit> edits)
        => ApplyEdits(basis, edits, null);

    internal TextChange? ApplyEdits(TextSnapshot basis, ReadOnlySpan<TextEdit> edits,
        Func<TextChange, SelectionHistory>? selectionHistory)
    {
        EnsureWritable();
        if (basis != current) throw new InvalidOperationException("Expected the current snapshot of this document.");
        var change = Prepare(basis, edits, out var replacements);
        if (change is not null && selectionHistory is not null)
            change = change.WithSelections(selectionHistory(change));
        if (change is not null) Commit(change, replacements);
        return change;
    }

    // Providers are optional. Reject malformed or stale proposals before
    // touching the selection, history or subscribers, including at a text join.
    internal bool TryApplySuggestion(TextSnapshot basis, ReadOnlySpan<TextEdit> edits, ReadOnlySpan<TextSpan> stops = default)
    {
        if (!TryPrepare(basis, edits, out var change, out var replacements)) return false;
        foreach (var selection in stops)
            if (!selection.IsEditableIn(change?.After ?? basis)) return false;
        if (change is not null) Commit(change, replacements);
        return change is not null || !stops.IsEmpty;
    }

    private bool TryPrepare(TextSnapshot basis, ReadOnlySpan<TextEdit> edits, out TextChange? change, out string[]? replacements)
    {
        change = null;
        replacements = null;
        if (IsReadOnly || publishing || basis != current || edits.IsEmpty) return false;
        int remaining = HistoryCharacters;
        try
        {
            foreach (var edit in edits)
            {
                var (start, end) = basis.Range(edit.Start, edit.End);
                if (edit.Text is null || edit.Text.Length > remaining - (end - start) ||
                    basis.Clamp(edit.Start) != edit.Start || basis.Clamp(edit.End) != edit.End) return false;
                remaining -= end - start + edit.Text.Length;
            }
            change = Prepare(basis, edits, out replacements);
        }
        catch (ArgumentException) { return false; }

        return true;
    }

    private static TextChange? Prepare(TextSnapshot basis, ReadOnlySpan<TextEdit> edits, out string[]? replacements)
    {
        replacements = null;
        if (edits.IsEmpty) return null;
        for (int i = 1; i < edits.Length; i++)
        {
            if (edits[i - 1].Start.CompareTo(edits[i].Start) <= 0) continue;
            var sorted = edits.ToArray();
            Array.Sort(sorted, static (a, b) => a.Start.CompareTo(b.Start));
            edits = sorted;
            break;
        }

        if (edits.Length > 1) replacements = new string[edits.Length];
        var deltas = new TextDelta[edits.Length];
        int count = 0, shift = 0, weight = 0;
        int previousStart = -1, previousEnd = -1;
        for (int i = 0; i < edits.Length; i++)
        {
            var edit = edits[i];
            ArgumentNullException.ThrowIfNull(edit.Text);
            var (start, end) = basis.Range(edit.Start, edit.End);
            if (start < previousEnd || start == previousStart)
                throw new ArgumentException("Overlapping or ambiguous edit ranges.", nameof(edits));
            previousStart = start;
            previousEnd = end;
            int removed = end - start;
            if (removed == edit.Text.Length && basis.Root.Slice(start, removed) == edit.Text) continue;
            if (replacements is not null) replacements[count] = edit.Text;
            deltas[count++] = new(start, removed, checked(start + shift), edit.Text.Length);
            shift = checked(shift + edit.Text.Length - removed);
            weight = checked(weight + edit.Text.Length + removed);
        }
        if (count == 0) return null;
        if (count < deltas.Length) Array.Resize(ref deltas, count);

        var root = count == 1
            ? basis.Root.Replace(deltas[0].OldStart, deltas[0].OldLength, replacements?[0] ?? edits[0].Text)
            : basis.Root.ReplaceBatch(deltas, replacements!, 0, count, 0);

        long version = basis.Version + 1;
        var after = new TextSnapshot(basis.Owner, root, version, version);
        return new TextChange(basis, after, deltas, weight);
    }

    private void Commit(TextChange change, string[]? replacements)
    {
        Record(new(change, replacements));
        Publish(change);
    }

    private void Record(TextChange.HistoryEntry entry)
    {
        redo.Clear();
        undo.AddLast(entry);
        historySize += entry.Weight;
        historyRanges += entry.RangeCount;
        while (undo.Count > HistoryLimit || historySize > HistoryCharacters || historyRanges > HistoryRanges)
        {
            historySize -= undo.First!.Value.Weight;
            historyRanges -= undo.First.Value.RangeCount;
            undo.RemoveFirst();
        }
    }

    /// <summary>Restore the preceding retained revision, returning its edit endpoint or null.</summary>
    public TextPoint? Undo() => Replay(reverse: true);

    /// <summary>Replay a retained edit, returning its endpoint or null.</summary>
    public TextPoint? Redo() => Replay(reverse: false);

    private TextPoint? Replay(bool reverse)
    {
        EnsureWritable();
        if (Top(reverse) is not { } edit) return null;
        if (edit.Group != null) return edit.Group.Replay(this, reverse);
        var change = edit.Replay(current, reverse);
        MoveHistory(edit, reverse);
        Publish(change);
        return change.NewEnd;
    }

    private void MoveHistory(TextChange.HistoryEntry edit, bool reverse)
    {
        if (reverse)
        {
            undo.RemoveLast();
            historySize -= edit.Weight;
            historyRanges -= edit.RangeCount;
            redo.Push(edit);
        }
        else
        {
            redo.Pop();
            undo.AddLast(edit);
            historySize += edit.Weight;
            historyRanges += edit.RangeCount;
        }
    }

    private void EnsureWritable()
    {
        if (IsReadOnly) throw new InvalidOperationException("Cannot edit a read-only snapshot.");
        if (publishing) throw new InvalidOperationException("Cannot edit while notifying views.");
    }

    private void Publish(TextChange change)
    {
        Volatile.Write(ref current, change.After);
        publishing = true;
        try { Changed?.Invoke(change); }
        finally { publishing = false; }
    }
}
