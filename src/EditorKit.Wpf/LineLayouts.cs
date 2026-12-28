using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using EditorKit.Core;

namespace EditorKit.Wpf;

// Every cached TextLine belongs to this view. Release native layouts on eviction,
// font or DPI changes, and when the host removes the control from the tree.
internal sealed class LineLayouts(double size, double density, Palette colors, int tabSize) : ILineMetrics, IDisposable
{
    private readonly TextFormatter formatter = TextFormatter.Create();
    private readonly Dictionary<int, Row> rows = [];
    private readonly Style normal = new(size, colors.Ink) { PixelsPerDip = density };
    private readonly Dictionary<TokenKind, Style> styles = [];
    private double cell;

    public double CellWidth
    {
        get
        {
            if (cell > 0) return cell;
            var sample = new Source("0", this, null, 0) { PixelsPerDip = density };
            using var line = formatter.FormatLine(sample, 0, 1000, new Paragraph(normal, 0, false), null);
            return cell = Math.Max(1, line.WidthIncludingTrailingWhitespace);
        }
    }

    public int Count => rows.Count;

    public void Discard(int first = 0, int last = int.MaxValue)
    {
        foreach (var (index, row) in rows)
        {
            if (index < first || index > last) continue;
            row.Layout.Dispose();
            rows.Remove(index);
        }
    }

    public void Dispose()
    {
        Discard();
        formatter.Dispose();
    }

    public int[] MeasureWrap(string text, int columns)
    {
        var source = new Source(text, this, null, 0) { PixelsPerDip = density };
        var paragraph = new Paragraph(normal, CellWidth * tabSize, true);
        List<int> breaks = [0];
        int start = 0;
        while (start < text.Length)
        {
            using var line = formatter.FormatLine(source, start, columns * CellWidth + .01, paragraph, null);
            start += Math.Max(1, line.Length);
            if (start < text.Length) breaks.Add(start);
        }
        return breaks.ToArray();
    }

    public Row Get(EditorDocument doc, VisualLine segment, double offset, double width, LanguageAnalysis? analysis)
    {
        var (start, end, origin) = segment.Window(doc, offset, width, CellWidth);
        if (rows.TryGetValue(segment.Index, out var cached))
        {
            if (cached.Start == start && cached.End == end && cached.Line == segment.Line) return cached;
            cached.Layout.Dispose();
        }
        var text = doc.GetLineSlice(segment.Line, start, end - start);
        int basis = doc.Snapshot.GetOffset(new(segment.Line, start));
        var source = new Source(text, this, analysis, basis) { PixelsPerDip = density };
        var layout = formatter.FormatLine(source, 0, 1_000_000, new Paragraph(normal, CellWidth * tabSize, false), null);
        return rows[segment.Index] = new(segment.Line, start, end, origin, layout, CellWidth);
    }

    internal sealed record Row(int Line, int Start, int End, double Origin, TextLine Layout, double CellWidth)
    {
        public double X(int column) => Origin + (column < Start || column > End || Start == End
            ? (column - Start) * CellWidth
            : Layout.GetDistanceFromCharacterHit(new CharacterHit(column - Start, 0)));

        public int Column(double x)
        {
            if (Start == End) return Start;
            var hit = Layout.GetCharacterHitFromDistance(x - Origin);
            return Math.Clamp(Start + hit.FirstCharacterIndex + hit.TrailingLength, Start, End);
        }

        public IEnumerable<Rect> Bounds(int from, int to)
        {
            int left = Math.Max(from, Start), right = Math.Min(to, End);
            if (right <= left) yield break;
            foreach (var region in Layout.GetTextBounds(left - Start, right - left))
                yield return region.Rectangle;
        }
    }

    private Style For(TokenKind? kind)
    {
        if (kind is null) return normal;
        if (!styles.TryGetValue(kind.Value, out var style))
            styles[kind.Value] = style = new(size, colors.Token(kind.Value)) { PixelsPerDip = density };
        return style;
    }

    private sealed class Source(string text, LineLayouts owner, LanguageAnalysis? analysis, int basis) : TextSource
    {
        public override TextRun GetTextRun(int index)
        {
            if (index >= text.Length) return new TextEndOfParagraph(1);
            int end = text.Length;
            TokenKind? kind = null;
            if (analysis is { Tokens.IsDefaultOrEmpty: false })
            {
                int absolute = basis + index;
                int i = analysis.FirstTokenAt(absolute);
                if (i < analysis.Tokens.Length)
                {
                    var token = analysis.Tokens[i];
                    bool inside = token.Span.Contains(absolute);
                    end = Math.Min(end, (inside ? token.Span.End : token.Span.Start) - basis);
                    if (inside) kind = token.Kind;
                }
            }
            return new TextCharacters(text, index, Math.Max(1, end - index), owner.For(kind));
        }

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int limit)
        {
            int count = Math.Min(text.Length, limit);
            return new(count, new(CultureInfo.InvariantCulture, new CharacterBufferRange(text, 0, count)));
        }

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int index) => index;
    }

    private sealed class Paragraph(Style style, double tab, bool wrap) : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override double LineHeight => 0;
        public override bool FirstLineInParagraph => true;
        public override TextRunProperties DefaultTextRunProperties => style;
        public override TextWrapping TextWrapping => wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
        public override double DefaultIncrementalTab => tab > 0 ? tab : base.DefaultIncrementalTab;
    }

    internal static readonly Typeface Face = new("Consolas");

    private sealed class Style(double size, Brush foreground) : TextRunProperties
    {
        public override Typeface Typeface => Face;
        public override double FontRenderingEmSize => size;
        public override double FontHintingEmSize => size;
        public override TextDecorationCollection? TextDecorations => null;
        public override Brush ForegroundBrush => foreground;
        public override Brush BackgroundBrush => Brushes.Transparent;
        public override CultureInfo CultureInfo => CultureInfo.InvariantCulture;
        public override TextEffectCollection? TextEffects => null;
    }
}
