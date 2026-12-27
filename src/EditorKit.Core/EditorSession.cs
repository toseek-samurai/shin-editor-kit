using System.Collections.Immutable;

namespace EditorKit.Core;

/// <summary>Selections and editing commands for one view. Dispose when the view detaches.</summary>
public sealed partial class EditorSession : IDisposable
{
    private readonly object identity = new();
    private SelectionSet selection = SelectionSet.Single(default);
    private int[]? desiredColumns;
    private bool navigatingHistory;

    /// <summary>Maximum interactive ranges per view. Use document batches for larger refactorings.</summary>
    public const int MaximumSelections = 10_000;

    /// <summary>Attach a selection to a document and track changes until disposed.</summary>
    public EditorSession(EditorDocument document)
    {
        Document = document;
        document.Changed += OnDocumentChanged;
    }

    /// <summary>Shared text and undo history for this view.</summary>
    public EditorDocument Document { get; }
    /// <summary>Immutable, nonempty set of disjoint ranges in document order.</summary>
    public ImmutableArray<EditorSelection> Selections => selection.Ranges;
    /// <summary>Index of the range controlling navigation, scrolling and input composition.</summary>
    public int PrimaryIndex => selection.Primary;
    private EditorSelection Primary => Selections[PrimaryIndex];
    /// <summary>Fixed end of the primary selection.</summary>
    public TextPoint Anchor => Primary.Anchor;
    /// <summary>Active end of the primary selection.</summary>
    public TextPoint Caret => Primary.Caret;
    /// <summary>True when the primary range contains text.</summary>
    public bool HasSelection => !Primary.IsEmpty;
    /// <summary>Earlier primary endpoint, independent of direction.</summary>
    public TextPoint Start => Primary.Start;
    /// <summary>Later primary endpoint, exclusive.</summary>
    public TextPoint End => Primary.End;
    /// <summary>Primary text only. Use <see cref="CopyText"/> for the clipboard.</summary>
    public string SelectedText => Document.GetText(Start, End);

    /// <summary>Replace every range with a single selection, clamped to grapheme boundaries.</summary>
    public void Select(TextPoint anchor, TextPoint caret)
    {
        desiredColumns = null;
        selection = SelectionSet.Single(Clamp(new(anchor, caret)));
    }

    /// <summary>Replace all ranges. The primary index refers to the input order, before sorting and merging.</summary>
    public void SetSelections(ReadOnlySpan<EditorSelection> ranges, int primaryIndex = 0)
    {
        if (ranges.Length is 0 or > MaximumSelections) throw new ArgumentOutOfRangeException(nameof(ranges));
        if ((uint)primaryIndex >= ranges.Length) throw new ArgumentOutOfRangeException(nameof(primaryIndex));
        var clamped = new EditorSelection[ranges.Length];
        for (int i = 0; i < ranges.Length; i++) clamped[i] = Clamp(ranges[i]);
        Set(clamped, primaryIndex);
    }

    /// <summary>Add a new primary range, merging overlaps. False at the interactive limit.</summary>
    public bool AddSelection(EditorSelection range)
    {
        if (Selections.Length == MaximumSelections) return false;
        EditorSelection[] ranges = [.. Selections, Clamp(range)];
        Set(ranges, ranges.Length - 1);
        return true;
    }

    /// <summary>Retain just the primary selection, including its original direction.</summary>
    public void ClearSecondarySelections() => Select(Anchor, Caret);

    /// <summary>Make all current matches editable ranges. Refuse stale, empty or oversized results as a unit.</summary>
    public bool SelectAllMatches(SearchResults matches)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Snapshot != Document.Snapshot || matches.Count is 0 or > MaximumSelections) return false;
        int primary = matches.FirstAtOrAfter(matches.Snapshot.GetOffset(Start));
        var ranges = new EditorSelection[matches.Count];
        for (int i = 0; i < ranges.Length; i++)
        {
            var (start, end) = matches[i];
            ranges[i] = new(start, end);
        }
        Set(ranges, primary == matches.Count ? 0 : primary);
        return true;
    }

    /// <summary>Add the next unselected match, wrapping once. Stale results are ignored.</summary>
    public bool AddNextMatch(SearchResults matches)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Snapshot != Document.Snapshot || Selections.Length == MaximumSelections) return false;
        int first = matches.FirstAtOrAfter(matches.Snapshot.GetOffset(End));
        for (int i = 0; i < matches.Count; i++)
        {
            var (start, end) = matches[(first + i) % matches.Count];
            int lo = 0, hi = Selections.Length;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (Selections[mid].End.CompareTo(start) <= 0) lo = mid + 1;
                else hi = mid;
            }
            if (lo == Selections.Length || Selections[lo].Start.CompareTo(end) >= 0)
                return AddSelection(new(start, end));
        }
        return false;
    }

    private EditorSelection Clamp(EditorSelection range)
    {
        var caret = Document.Clamp(range.Caret);
        return new(range.IsEmpty ? caret : Document.Clamp(range.Anchor), caret);
    }

    private void Set(EditorSelection[] ranges, int primary)
    {
        desiredColumns = null;
        selection = SelectionSet.Normalize(ranges, primary);
    }

    /// <summary>Move to one absolute target, optionally extending from the primary anchor.</summary>
    public void MoveTo(TextPoint point, bool extend = false) => Select(extend ? Anchor : point, point);

    /// <summary>Move by logical lines, remembering each caret's preferred column across short lines.</summary>
    public void MoveVertical(int delta, bool extend = false)
    {
        var columns = desiredColumns ?? new int[Selections.Length];
        var moved = new EditorSelection[Selections.Length];
        for (int i = 0; i < moved.Length; i++)
        {
            var range = Selections[i];
            if (desiredColumns is null) columns[i] = range.Caret.Column;
            int line = (int)Math.Clamp((long)range.Caret.Line + delta, 0, Document.LineCount - 1);
            var target = Document.Clamp(new(line, columns[i]));
            moved[i] = range.MoveTo(target, extend);
        }
        Set(moved, PrimaryIndex);
        if (Selections.Length == columns.Length) desiredColumns = columns;
    }

    /// <summary>Step by a grapheme or line break, or collapse each selection in that direction.</summary>
    public void MoveHorizontal(bool right, bool extend = false)
    {
        var moved = new EditorSelection[Selections.Length];
        for (int i = 0; i < moved.Length; i++)
        {
            var range = Selections[i];
            var target = !range.IsEmpty && !extend ? right ? range.End : range.Start : Adjacent(range.Caret, right);
            moved[i] = range.MoveTo(target, extend);
        }
        Set(moved, PrimaryIndex);
    }

    /// <summary>Move each caret to the next or preceding word boundary.</summary>
    public void MoveWord(bool right, bool extend = false)
    {
        var moved = new EditorSelection[Selections.Length];
        string? text = null;
        int line = -1;
        for (int i = 0; i < moved.Length; i++)
        {
            var range = Selections[i];
            if (line != range.Caret.Line) text = Document.GetLine(line = range.Caret.Line);
            moved[i] = range.MoveTo(WordBoundary(range.Caret, right, text!), extend);
        }
        Set(moved, PrimaryIndex);
    }

    private TextPoint WordBoundary(TextPoint point, bool right, string text)
    {
        var (line, column) = point;
        if (right && column == text.Length || !right && column == 0) return Adjacent(point, right);
        if (right)
        {
            while (column < text.Length && !IsWord(text[column])) column++;
            while (column < text.Length && IsWord(text[column])) column++;
        }
        else
        {
            while (column > 0 && !IsWord(text[column - 1])) column--;
            while (column > 0 && IsWord(text[column - 1])) column--;
        }
        return Document.Clamp(new(line, column), forward: right);
    }

    /// <summary>Select the word or text element at a logical point as a single selection.</summary>
    public void SelectWord(TextPoint point)
    {
        var word = WordAt(point);
        Select(word.Anchor, word.Caret);
    }

    /// <summary>Get a clamped word or grapheme without changing any selections.</summary>
    public EditorSelection WordAt(TextPoint point)
    {
        point = Document.Clamp(point);
        var text = Document.GetLine(point.Line);
        var start = Document.Clamp(new(point.Line, Math.Min(point.Column, Math.Max(0, text.Length - 1)))).Column;
        var end = Math.Min(start + 1, text.Length);
        if (start < text.Length && IsWord(text[start]))
        {
            while (start > 0 && IsWord(text[start - 1])) start--;
            while (end < text.Length && IsWord(text[end])) end++;
        }
        return new(new(point.Line, start), Document.Clamp(new(point.Line, end), forward: true));
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_' ||
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or
            System.Globalization.UnicodeCategory.SpacingCombiningMark;

    private TextPoint Adjacent(TextPoint point, bool right)
    {
        var (line, column) = point;
        if (right && column == Document.GetLineLength(line))
            return line + 1 < Document.LineCount ? new(line + 1, 0) : point;
        if (!right && column == 0)
            return line > 0 ? new(line - 1, Document.GetLineLength(line - 1)) : point;
        return Document.Clamp(new(line, column + (right ? 1 : -1)), forward: right);
    }

    /// <summary>Undo one shared transaction. Restore this view's multi-selection when available.</summary>
    public void Undo() => NavigateHistory(undo: true);

    /// <summary>Replay one shared transaction. Restore this view's resulting carets when available.</summary>
    public void Redo() => NavigateHistory(undo: false);

    private void NavigateHistory(bool undo)
    {
        if (Document.IsReadOnly) return;
        navigatingHistory = true;
        try
        {
            if (undo) Document.Undo();
            else Document.Redo();
        }
        finally { navigatingHistory = false; }
    }

    private void OnDocumentChanged(TextChange change)
    {
        desiredColumns = null;
        if (change.Selections is { } history && history.Owner == identity)
            selection = history.After;
        else if (navigatingHistory && Selections.Length == 1)
            MoveTo(change.NewEnd);
        else
            selection = selection.Translate(change);
    }

    /// <summary>Stop tracking document changes. Does not close the document.</summary>
    public void Dispose() => Document.Changed -= OnDocumentChanged;
}
