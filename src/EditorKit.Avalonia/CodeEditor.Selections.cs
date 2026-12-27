using System.Collections.Immutable;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using EditorKit.Core;

namespace EditorKit.Avalonia;

public sealed partial class CodeEditor
{
    private ImmutableArray<EditorSelection> dragBase;
    private TextPoint dragAnchor;
    private (double X, int Row)? columnOrigin;
    private double? stackX;
    private double[]? desiredXs;
    private CancellationTokenSource? occurrenceRequest;
    private SearchResults? occurrences;

    /// <summary>Immutable document-ordered ranges. Empty while detached.</summary>
    public ImmutableArray<EditorSelection> Selections => session?.Selections ?? [];
    /// <summary>Index of the range controlling scroll and IME, or -1 while detached.</summary>
    public int PrimaryIndex => session?.PrimaryIndex ?? -1;

    /// <summary>Replace all selections of the attached view and reveal the active end of the primary range.</summary>
    public void SetSelections(ReadOnlySpan<EditorSelection> ranges, int primaryIndex = 0)
    {
        session?.SetSelections(ranges, primaryIndex);
        Reveal();
    }

    /// <summary>Add a caret or directional selection and make it primary.</summary>
    public bool AddSelection(EditorSelection range)
    {
        if (session?.AddSelection(range) != true) return false;
        Reveal();
        return true;
    }

    /// <summary>Keep the primary selection and discard the others.</summary>
    public void ClearSecondarySelections()
    {
        session?.ClearSecondarySelections();
        Reveal();
    }

    /// <summary>Turn the current search highlights into independent selections. Never selects a partial result.</summary>
    public bool SelectAllMatches()
    {
        if (Matches is null || session?.SelectAllMatches(Matches) != true) return false;
        Reveal();
        return true;
    }

    /// <summary>Select the word at an empty caret, or add the next case-sensitive literal occurrence.</summary>
    public Task<bool> SelectNextOccurrenceAsync() => SelectOccurrencesAsync(all: false);

    /// <summary>Select all case-sensitive literal occurrences of the primary text or word.</summary>
    public Task<bool> SelectAllOccurrencesAsync() => SelectOccurrencesAsync(all: true);

    private async Task<bool> SelectOccurrencesAsync(bool all)
    {
        if (session is not { } view || input.Preedit.Length > 0) return false;
        if (!view.HasSelection)
        {
            var word = view.WordAt(Caret);
            if (word.IsEmpty) return false;
            if (view.Selections.Length == 1) view.Select(word.Anchor, word.Caret);
            else if (!view.AddSelection(word)) return false;
            Reveal();
            if (!all) return true;
        }

        var basis = view.Document.Snapshot;
        var ranges = view.Selections;
        string query = view.SelectedText;
        if (occurrences is not { } found || found.Snapshot != basis || found.Query != query)
        {
            occurrenceRequest?.Cancel();
            using var request = new CancellationTokenSource();
            occurrenceRequest = request;
            var token = request.Token;
            try
            {
                found = await Task.Run(() => SearchResults.Find(basis, query, matchCase: true,
                    cancellationToken: token), token);
                if (token.IsCancellationRequested || view != session || view.Document.Snapshot != basis ||
                    view.Selections != ranges) return false;
                occurrences = found;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
            finally
            {
                if (occurrenceRequest == request) occurrenceRequest = null;
            }
        }
        bool changed = all ? view.SelectAllMatches(found) : view.AddNextMatch(found);
        if (changed) Reveal();
        return changed;
    }

    private bool SelectionKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Selections.Length > 1)
        {
            ClearSecondarySelections();
            return true;
        }
        if (e.Key == Key.I && e.KeyModifiers == (KeyModifiers.Alt | KeyModifiers.Shift))
        {
            if (session!.AddCaretsToLineEnds()) Reveal();
            return true;
        }
        if (e.Key is Key.Up or Key.Down && e.KeyModifiers == (Shortcut | KeyModifiers.Alt))
        {
            int row = CaretRow + (e.Key == Key.Up ? -1 : 1);
            if (row >= 0 && row < visual.Count)
            {
                stackX ??= CaretRect.X - TextLeft;
                var target = Hit(row, stackX.Value);
                desiredXs = null;
                if (session!.AddSelection(new(target))) Reveal(visual.IndexOf(target) != row, keepX: true);
            }
            return true;
        }
        bool next = OperatingSystem.IsMacOS()
            ? e.Key == Key.G && e.KeyModifiers == KeyModifiers.Control
            : e.Key == Key.J && e.KeyModifiers == KeyModifiers.Alt;
        bool all = e.Key == Key.L && e.KeyModifiers == (Shortcut | KeyModifiers.Shift);
        if (!next && !all) return false;
        _ = SelectOccurrencesAsync(all);
        return true;
    }

    private void BeginSelection(PointerPressedEventArgs e, Point point, TextPoint hit, bool gutter)
    {
        if (gutter || e.ClickCount >= 3)
        {
            session!.Select(new(hit.Line, 0), new(hit.Line, session.Document.GetLineLength(hit.Line)));
            return;
        }

        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (e.ClickCount == 2 && !alt)
        {
            session!.SelectWord(hit);
            return;
        }

        dragging = true;
        e.Pointer.Capture(this);
        dragAnchor = shift && !alt ? Anchor : hit;
        if (alt && shift)
        {
            columnOrigin = (point.X - TextLeft, RowAt(point.Y));
            session!.MoveTo(hit);
        }
        else if (alt)
        {
            dragBase = Selections;
            for (int i = 0; i < dragBase.Length && dragBase.Length > 1; i++)
            {
                var range = dragBase[i];
                if (hit.CompareTo(range.Start) < 0 || hit.CompareTo(range.End) > 0) continue;
                dragBase = dragBase.RemoveAt(i);
                int primary = i < PrimaryIndex ? PrimaryIndex - 1 : Math.Min(PrimaryIndex, dragBase.Length - 1);
                session!.SetSelections(dragBase.AsSpan(), primary);
                return;
            }
            session!.AddSelection(new(hit));
        }
        else session!.MoveTo(hit, shift);
    }

    private void DragSelection(Point point, TextPoint hit)
    {
        if (session is null) return;
        if (columnOrigin is { } origin)
        {
            int row = RowAt(point.Y);
            if (origin.Row >= visual.Count) return;
            int first = Math.Min(row, origin.Row);
            int count = Math.Abs(row - origin.Row) + 1;
            if (count > EditorSession.MaximumSelections) return;
            var ranges = new EditorSelection[count];
            for (int i = 0; i < count; i++)
                ranges[i] = new(Hit(first + i, origin.X), Hit(first + i, point.X - TextLeft));
            session.SetSelections(ranges, row - first);
        }
        else if (!dragBase.IsDefault)
        {
            if (dragBase.Length == EditorSession.MaximumSelections || hit == dragAnchor) return;
            session.SetSelections([.. dragBase, new(dragAnchor, hit)], dragBase.Length);
        }
        else session.Select(dragAnchor, hit);
    }

    private void EndSelection()
    {
        dragging = false;
        dragBase = default;
        columnOrigin = null;
    }

    private void MoveOnVisualRows(int delta, bool extend)
    {
        var ranges = Selections.ToArray();
        stackX = null;
        var columns = desiredXs ?? new double[ranges.Length];
        int primary = PrimaryIndex;
        var snapshot = session!.Document.Snapshot;
        bool fixedWidth = ranges.Length > 1 && snapshot.IsAscii && !snapshot.ContainsTabs;
        int first = FirstRow;
        int last = first + (int)(viewportHeight / RowHeight) + 1;
        bool end = false;
        for (int i = 0; i < ranges.Length; i++)
        {
            var range = ranges[i];
            int row = visual.IndexOf(range.Caret, trailing);
            int target = Math.Clamp(row + delta, 0, visual.Count - 1);
            TextPoint point;
            if (fixedWidth)
            {
                var segment = visual[target];
                if (desiredXs is null) columns[i] = (range.Caret.Column - visual[row].Start) * layouts.CellWidth;
                int column = segment.Start + (int)Math.Round(columns[i] / layouts.CellWidth);
                point = new(segment.Line, Math.Min(segment.End, column));
            }
            else
            {
                if (desiredXs is null) columns[i] = Row(visual[row]).X(range.Caret.Column);
                point = Hit(target, columns[i]);
                if (row < first || row > last) layouts.Remove(row);
                if (target < first || target > last) layouts.Remove(target);
            }
            ranges[i] = new(extend ? range.Anchor : point, point);
            if (i == primary) end = visual.IndexOf(point) != target;
        }
        session.SetSelections(ranges, primary);
        desiredXs = Selections.Length == columns.Length ? columns : null;
        Reveal(end, keepX: true);
    }

    private void MoveToRowEdge(bool end, bool extend)
    {
        var ranges = Selections.ToArray();
        for (int i = 0; i < ranges.Length; i++)
        {
            var row = visual[visual.IndexOf(ranges[i].Caret, trailing)];
            var point = new TextPoint(row.Line, end ? row.End : row.Start);
            ranges[i] = new(extend ? ranges[i].Anchor : point, point);
        }
        session!.SetSelections(ranges, PrimaryIndex);
        Reveal(atRowEnd: end);
    }

    // Locate only ranges touching the shaped window, including its endpoint.
    // A million-column logical line can span many thousands of visual rows.
    private ReadOnlySpan<EditorSelection> VisibleRanges(LineLayouts.Row row, int line)
    {
        var ranges = Selections.AsSpan();
        int lo = 0, hi = ranges.Length;
        var from = new TextPoint(line, row.Start);
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (ranges[mid].End.CompareTo(from) < 0) lo = mid + 1;
            else hi = mid;
        }
        int end = lo;
        var to = new TextPoint(line, row.End);
        while (end < ranges.Length && ranges[end].Start.CompareTo(to) <= 0) end++;
        return ranges[lo..end];
    }

    private void DrawSecondaryCarets(DrawingContext context, ReadOnlySpan<EditorSelection> ranges,
        LineLayouts.Row row, int index, double y)
    {
        foreach (var range in ranges)
        {
            if (range.Caret == Caret || visual.IndexOf(range.Caret, trailing) != index) continue;
            var x = TextLeft + row.X(range.Caret.Column);
            context.FillRectangle(Colors.Caret, new Rect(x, y + 2, 1.6, RowHeight - 4));
        }
    }
}
