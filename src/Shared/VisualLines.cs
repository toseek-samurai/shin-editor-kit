using System.Text;
using EditorKit.Core;

namespace EditorKit.Views;

internal interface ILineMetrics
{
    double CellWidth { get; }
    int[] MeasureWrap(string text, int columns);
}

internal readonly record struct VisualLine(int Index, int Line, int Start, int End)
{
    // Bound shaping work even on a minified line. Use the same slice for drawing and hit testing.
    public (int Start, int End, double Origin) Window(EditorDocument doc, double offset, double width, double cell)
    {
        if (End - Start <= 4096) return (Start, End, 0);
        int left = (int)(offset / cell);
        int start = doc.Clamp(new(Line, Math.Max(0, left / 128 * 128 - 128))).Column;
        int end = doc.Clamp(new(Line, start + 384 + (int)(width / cell)), forward: true).Column;
        return (start, end, start * cell);
    }
}

// A view-local prefix index. ASCII rows use arithmetic, not an array of glyphs
// or a TextLayout per logical line. Only exceptional breaks require storage.
internal sealed class VisualLines
{
    private int[]? first;
    private readonly Dictionary<int, int[]> measured = new();
    private readonly Dictionary<int, int> folds = [];
    private readonly Dictionary<int, int> collapsed = [];
    private bool foldsChanged;
    private TextSnapshot? snapshot;
    private int columns;
    private double cell;

    public int Count => first?[^1] ?? snapshot?.LineCount ?? 0;
    public int First(int line) => first?[line] ?? line;
    public bool HasCollapsed => collapsed.Count > 0;
    public bool IsCollapsed(int line) => collapsed.ContainsKey(line);
    public bool CanFold(int line) => folds.ContainsKey(line) || IsCollapsed(line);

    public void ClearFolds()
    {
        folds.Clear();
        foldsChanged |= HasCollapsed;
        collapsed.Clear();
    }

    public void SetFolds(ReadOnlySpan<FoldRange> ranges)
    {
        folds.Clear();
        foreach (var (start, end) in ranges)
            if (start >= 0 && end < snapshot?.LineCount && end - start > 1)
                folds[start] = Math.Max(end, folds.GetValueOrDefault(start));
        foreach (var (start, end) in collapsed)
            if (folds.GetValueOrDefault(start) != end) foldsChanged |= collapsed.Remove(start);
    }

    public bool Toggle(int line)
    {
        if (!collapsed.Remove(line))
        {
            if (!folds.TryGetValue(line, out int end)) return false;
            collapsed.Add(line, end);
        }
        foldsChanged = true;
        return true;
    }

    public bool Reveal(int line)
    {
        bool changed = false;
        foreach (var (start, end) in collapsed)
            if (start < line && line < end) changed |= collapsed.Remove(start);
        foldsChanged |= changed;
        return changed;
    }

    public void Edited(TextChange change)
    {
        folds.Clear();
        if (!HasCollapsed) return;
        var prior = collapsed.ToArray();
        collapsed.Clear();
        foreach (var (start, end) in prior)
        {
            if (change.Start.Line > end) collapsed[start] = end;
            else if (change.OldEnd.Line < start)
            {
                int shift = change.After.LineCount - change.Before.LineCount;
                collapsed[start + shift] = end + shift;
            }
        }
        foldsChanged = true;
    }

    public bool Configure(TextSnapshot? source, int capacity, ILineMetrics layouts, TextChange? change,
        bool metricsChanged = false)
    {
        bool resize = metricsChanged || foldsChanged || columns != capacity || !cell.Equals(layouts.CellWidth);
        foldsChanged = false;
        if (!resize && source == snapshot) return false;
        bool incremental = !resize && first is not null && change is not null && change.Before == snapshot &&
                           change.After == source && source.LineCount == snapshot!.LineCount;
        snapshot = source;
        columns = capacity;
        cell = layouts.CellWidth;
        if (source is null || !HasCollapsed && (columns == 0 ||
            source.IsAscii && !source.ContainsTabs && source.LongestLine <= columns))
        {
            bool reset = first is not null || resize;
            first = null;
            measured.Clear();
            return reset;
        }

        if (!incremental)
        {
            first = new int[source.LineCount + 1];
            measured.Clear();
        }
        int begin = incremental ? change!.Start.Line : 0;
        int end = incremental ? Math.Max(change!.OldEnd.Line, change.NewEnd.Line) + 1 : source.LineCount;
        int previous = first![end];
        int hiddenUntil = 0;
        for (int line = begin; line < end; line++)
        {
            int count = line < hiddenUntil ? 0 : columns == 0 ? 1 : CountRows(source, line, layouts);
            first[line + 1] = checked(first[line] + count);
            if (collapsed.TryGetValue(line, out int last)) hiddenUntil = Math.Max(hiddenUntil, last);
        }
        int shift = first[end] - previous;
        if (shift != 0)
            for (int i = end + 1; i < first.Length; i++) first[i] += shift;
        return !incremental;
    }

    private int CountRows(TextSnapshot source, int line, ILineMetrics layouts)
    {
        int length = source.GetLineLength(line);
        measured.Remove(line);
        if (length == 0) return 1;
        if (length <= columns && length <= 256 && (!source.IsAscii || source.ContainsTabs))
        {
            Span<char> sample = stackalloc char[length];
            source.CopyTo(source.GetOffset(new(line, 0)), sample);
            if (Ascii.IsValid(sample) && !sample.Contains('\t')) return 1;
        }
        if (!source.IsAscii || source.ContainsTabs || length > columns && length <= 4096)
        {
            var text = source.GetLine(line);
            if (!Ascii.IsValid(text) || text.Contains('\t'))
            {
                var starts = layouts.MeasureWrap(text, columns);
                if (starts.Length > 1) measured[line] = starts;
                return starts.Length;
            }
            if (length > columns && length <= 4096 && text.Contains(' '))
            {
                var breaks = new List<int> { 0 };
                int start = 0;
                while (length - start > columns)
                {
                    var chunk = text.AsSpan(start, columns);
                    int space = chunk.LastIndexOf(' ');
                    int width = space < 0 || chunk[..space].IsWhiteSpace() ? columns : space + 1;
                    start += width;
                    breaks.Add(start);
                }
                measured[line] = breaks.ToArray();
                return breaks.Count;
            }
        }
        return 1 + (length - 1) / columns;
    }

    public int IndexOf(TextPoint point, bool trailing = false)
    {
        if (first is null) return point.Line;
        int start = first[point.Line];
        int count = first[point.Line + 1] - start;
        if (count == 0) return start - 1;
        if (count == 1) return start;
        int column = trailing && point.Column > 0 ? point.Column - 1 : point.Column;
        if (!measured.TryGetValue(point.Line, out var stops))
            return start + Math.Min(column / columns, count - 1);
        int i = Array.BinarySearch(stops, column);
        return start + (i < 0 ? ~i - 1 : i);
    }

    public VisualLine this[int index]
    {
        get
        {
            if (first is null) return new(index, index, 0, snapshot!.GetLineLength(index));
            // Collapsed rows share a prefix with the next visible line. Take
            // the last such line, not an arbitrary equal binary-search result.
            int line = 0, hi = first.Length - 1;
            while (line + 1 < hi)
            {
                int mid = line + (hi - line) / 2;
                if (first[mid] <= index) line = mid;
                else hi = mid;
            }
            int part = index - first[line];
            bool last = index + 1 == first[line + 1];
            if (measured.TryGetValue(line, out var stops))
                return new(index, line, stops[part], last ? snapshot!.GetLineLength(line) : stops[part + 1]);
            return new(index, line, part * columns, last ? snapshot!.GetLineLength(line) : (part + 1) * columns);
        }
    }
}
