using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using EditorKit.Core;

namespace EditorKit.Avalonia;

/// <summary>Line-relative UTF-16 span and text brush supplied by a host colorizer.</summary>
public readonly record struct Highlight(int Start, int Length, IBrush Brush);

internal sealed class LineLayouts : ILineMetrics
{
    private readonly Dictionary<int, Row> rows = new();
    private Dictionary<int, LineInlays>? hints;
    private static readonly IBrush LabelInk = Brush.Parse("#8CBBC4");
    private static readonly IBrush LabelPaper = Brush.Parse("#203B4858");

    internal void SetHints(EditorDocument? document = null, IEnumerable<(int Offset, string Text)>? items = null)
    {
        if (items == null && hints == null) return;
        hints = items != null && document != null ? LineInlays.Group(document, items) : null;
        Clear();
    }
    internal static readonly FontFamily DefaultFamily = new(OperatingSystem.IsMacOS()
        ? "Menlo" : OperatingSystem.IsWindows() ? "Consolas" : "DejaVu Sans Mono, Liberation Mono, monospace");
    private Typeface face = new(DefaultFamily);

    private double fontSize;
    public double CellWidth { get; private set; }
    public int Count => rows.Count;

    public bool Resize(double size, FontFamily family)
    {
        if (fontSize.Equals(size) && face.FontFamily.Equals(family)) return false;
        face = new(family);
        Clear();
        fontSize = size;
        using var measure = Text("0", Brushes.Black);
        CellWidth = measure.WidthIncludingTrailingWhitespace;
        return true;
    }

    public TextLayout Text(string text, IBrush brush) => new(text, face, fontSize, brush);

    public void Clear() => Discard(0, int.MaxValue);

    public void Remove(int index)
    {
        if (rows.Remove(index, out var row)) row.Dispose();
    }

    public void Discard(int first, int last)
    {
        foreach (var (line, row) in rows)
        {
            if (line < first || line > last) continue;
            row.Dispose();
            rows.Remove(line);
        }
    }

    public int[] MeasureWrap(string text, int columns)
    {
        // Keep shaping bounded even when a single logical line is very long.
        var starts = new List<int> { 0 };
        int start = 0;
        while (start < text.Length)
        {
            int end = start;
            while (end < text.Length && end - start < 2048)
                end += StringInfo.GetNextTextElementLength(text.AsSpan(end));
            using var layout = new TextLayout(text[start..end], face, fontSize, Brushes.Black,
                textWrapping: TextWrapping.Wrap, maxWidth: columns * CellWidth + 0.01);
            foreach (var line in layout.TextLines)
            {
                int at = start + line.FirstTextSourceIndex;
                if (at > starts[^1] && at < end) starts.Add(at);
            }
            if (end == text.Length) break;
            // The last row in a window may still have space; remeasure it with its tail.
            if (starts[^1] == start) starts.Add(end);
            start = starts[^1];
        }
        return starts.ToArray();
    }

    public Row Get(EditorDocument doc, VisualLine segment, double offset, double width, IBrush foreground,
        Func<string, IEnumerable<Highlight>>? highlight, Func<int, int, int, IEnumerable<Highlight>>? tokens,
        double available = double.PositiveInfinity)
    {
        int index = segment.Index, line = segment.Line;
        var (start, end, origin) = segment.Window(doc, offset, width, CellWidth);
        int length = doc.GetLineLength(line);

        if (rows.TryGetValue(index, out var cached))
        {
            if (cached.Start == start && cached.End == end && (hints == null || cached.Available == available)) return cached;
            cached.Dispose();
        }

        string text = doc.GetLineSlice(line, start, end - start);
        var labels = start == 0 && end == length ? hints?.GetValueOrDefault(line) : null;
        if (labels != null && (length + labels.Width) * CellWidth > available) labels = null;
        List<ValueSpan<TextRunProperties>>? spans = null;
        var highlights = tokens?.Invoke(line, start, end);
        if (highlights is null && highlight is not null && length <= 4096)
            highlights = highlight(text.Length == length ? text : doc.GetLine(line));
        if (highlights is not null)
        {
            foreach (var token in highlights)
            {
                if (token.Length <= 0 || token.Start < 0 || token.Start > length - token.Length) continue;
                int from = Math.Max(start, token.Start);
                int to = Math.Min(end, token.Start + token.Length);
                if (from >= to) continue;
                var props = new GenericTextRunProperties(face, fontSize, foregroundBrush: token.Brush);
                if (labels == null) (spans ??= []).Add(new(from - start, to - from, props));
                else foreach (var range in labels.Ranges(from, to))
                    (spans ??= []).Add(new(range.At, range.Length, props));
            }
        }
        if (labels != null)
        {
            text = labels.Project(text);
            var props = new GenericTextRunProperties(face, fontSize * .86, foregroundBrush: LabelInk, backgroundBrush: LabelPaper);
            foreach (var label in labels.Labels)
                (spans ??= []).Add(new(labels.Display(label.Column) - label.Text.Length, label.Text.Length, props));
            spans!.Sort((a,b) => a.Start.CompareTo(b.Start));
        }
        var layout = new TextLayout(text, face, fontSize, foreground, textStyleOverrides: spans);
        return rows[index] = new(start, end, layout, Text((line + 1).ToString(), foreground), CellWidth, origin, labels, available);
    }

    internal sealed class Row(int start, int end, TextLayout text, TextLayout number, double cellWidth, double origin,
        LineInlays? labels, double available) : IDisposable
    {
        public double Available => available;
        public int Start => start;
        public int End => end;
        public double Origin => origin;
        public TextLayout Text => text;
        public TextLayout Number => number;
        private TextLine Line => text.TextLines[0];
        private TextLayout? messageLayout;
        private (int Index, double Width) messageKey;

        public TextLayout Message(int index, string message, int count, double size, double width, IBrush brush)
        {
            if (messageLayout is not null && messageKey == (index, width)) return messageLayout;
            messageLayout?.Dispose();
            messageKey = (index, width);
            // Keep the full message in the analysis, not in a shaping buffer.
            int limit = Math.Min(message.Length, 256);
            if (limit > 0 && char.IsHighSurrogate(message[limit - 1])) limit--;
            string caption = message[..limit].ReplaceLineEndings(" ").Replace('\t', ' ');
            if (limit != message.Length) caption += "\u2026";
            if (count > 1) caption = $"+{count - 1}  {caption}";
            return messageLayout = new TextLayout(caption, Typeface.Default, size, brush,
                textTrimming: TextTrimming.CharacterEllipsis, maxWidth: width, maxLines: 1);
        }

        public double X(int column)
        {
            if (column < Start || column > End || Start == End) return Origin + (column - Start) * cellWidth;
            return Origin + Line.GetDistanceFromCharacterHit(new CharacterHit(labels?.Display(column) ?? column - Start));
        }

        public int ColumnAt(double x)
        {
            if (Start == End) return Start;
            var hit = Line.GetCharacterHitFromDistance(x - Origin);
            int at = hit.FirstCharacterIndex + hit.TrailingLength;
            return Math.Clamp(labels?.Source(at) ?? Start + at, Start, End);
        }

        public IEnumerable<Rect> Bounds(int from, int to)
        {
            from = Math.Max(from, Start);
            to = Math.Min(to, End);
            if (to <= from) yield break;
            if (labels != null)
            {
                foreach (var range in labels.Ranges(from, to))
                    foreach (var part in Line.GetTextBounds(range.At, range.Length))
                        yield return part.Rectangle;
                yield break;
            }
            foreach (var bounds in Line.GetTextBounds(from - Start, to - from))
                yield return bounds.Rectangle;
        }

        public void Dispose()
        {
            messageLayout?.Dispose();
            text.Dispose();
            number.Dispose();
        }
    }
}
