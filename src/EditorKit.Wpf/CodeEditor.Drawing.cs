using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using EditorKit.Core;

namespace EditorKit.Wpf;

internal sealed class Palette(bool dark)
{
    public static readonly Palette Dark = new(true);
    public static readonly Palette Light = new(false);

    public readonly Brush Paper = ColorOf(dark ? 0x15171e : 0xfcfcfe);
    public readonly Brush Ink = ColorOf(dark ? 0xdce1ed : 0x242937);
    public readonly Brush Muted = ColorOf(dark ? 0x929aaa : 0x626c80);
    public readonly Brush Active = ColorOf(dark ? 0x202632 : 0xf0f4fc);
    public readonly Brush Accent = ColorOf(dark ? 0x66e1be : 0x006d60);
    public readonly Brush Selection = ColorOf(dark ? 0x304b69 : 0xc6dfff);
    public readonly Brush Match = ColorOf(dark ? 0x624d24 : 0xffed9c);
    public readonly Brush Problem = ColorOf(dark ? 0xff8396 : 0xb21e39);
    public readonly Brush Warning = ColorOf(dark ? 0xf2c07f : 0x985400);
    public readonly Brush Blue = ColorOf(dark ? 0x80c1ff : 0x025eaa);
    private readonly Brush keyword = ColorOf(dark ? 0xc1a6fd : 0x653da7);
    private readonly Brush number = ColorOf(dark ? 0xffab8a : 0xa33f1f);
    private readonly Brush literal = ColorOf(dark ? 0xeacf8e : 0x826003);
    private readonly Brush parameter = ColorOf(dark ? 0xf3bfdb : 0x893862);

    private static Brush ColorOf(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    public Brush Token(TokenKind kind) => kind switch
    {
        TokenKind.Keyword => keyword, TokenKind.Type or TokenKind.Property => Blue,
        TokenKind.Number => number, TokenKind.Function => Accent, TokenKind.String => literal,
        TokenKind.Parameter => parameter, TokenKind.Comment => Muted, _ => Ink
    };

    public Brush Severity(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => Problem, DiagnosticSeverity.Warning => Warning, _ => Blue
    };
}

public sealed partial class CodeEditor
{
    private SearchResults? matches;

    /// <summary>Highlights for the attached revision. Cleared after an edit or a document switch.</summary>
    public SearchResults? Matches
    {
        get => matches;
        set
        {
            if (value is not null && value.Snapshot != session?.Document.Snapshot)
                throw new ArgumentException("Expected results for the current revision.", nameof(value));
            matches = value;
            InvalidateVisual();
        }
    }

    /// <inheritdoc/>
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Colors.Paper, null, new Rect(RenderSize));
        if (session is null || layouts is null || visual.Count == 0 || width <= Gutter || height <= Top) return;
        int first = FirstRow;
        int last = Math.Min(visual.Count - 1, (int)((height - Y(0)) / LineHeight));
        layouts.Discard(0, first - 1);
        layouts.Discard(last + 1, int.MaxValue);
        dc.PushClip(new RectangleGeometry(new Rect(0, Top, width, height - Top)));
        var snapshot = session.Document.Snapshot;
        int caretRow = CaretRow;
        for (int i = first; i <= last; i++)
        {
            var segment = visual[i];
            var row = Row(i);
            double y = Y(i);
            bool active = IsKeyboardFocused && i == caretRow;
            if (active) dc.DrawRectangle(Colors.Active, null, new Rect(0, y, width, LineHeight));
            if (ShowLineNumbers && segment.Start == 0)
            {
                var label = Label((row.Line + 1).ToString(CultureInfo.InvariantCulture), active ? Colors.Accent : Colors.Muted);
                dc.DrawText(label, new(Gutter - 21 - label.Width, y + (LineHeight - label.Height) / 2));
                if (visual.CanFold(row.Line))
                    dc.DrawText(Label(visual.IsCollapsed(row.Line) ? "+" : "-", Colors.Accent), new(Gutter - 15, y + 2));
            }

            int basis = snapshot.GetOffset(new(row.Line, 0));
            int start = basis + row.Start, end = basis + row.End;
            dc.PushClip(new RectangleGeometry(new Rect(Gutter, y, width - Gutter, LineHeight)));

            void Highlight(int from, int to, Brush brush)
            {
                foreach (var bounds in row.Bounds(from, to))
                    dc.DrawRectangle(brush, null, new Rect(Left + row.Origin + bounds.X, y, bounds.Width, LineHeight));
            }

            if (matches is { Count: > 0 })
            {
                int match = matches.FirstAtOrAfter(Math.Max(0, start - matches.Query.Length + 1));
                for (; match < matches.Count && matches.OffsetAt(match) < end; match++)
                {
                    int at = matches.OffsetAt(match) - basis;
                    Highlight(at, at + matches.Query.Length, Colors.Match);
                }
            }

            var ranges = Selections;
            int lo = 0, hi = ranges.Length;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (ranges[mid].End.CompareTo(new(row.Line, row.Start)) < 0) lo = mid + 1;
                else hi = mid;
            }
            int limit = lo;
            while (limit < ranges.Length && ranges[limit].Start.CompareTo(new(row.Line, row.End)) <= 0)
            {
                var range = ranges[limit++];
                if (range.IsEmpty) continue;
                Highlight(range.Start.Line == row.Line ? range.Start.Column : 0,
                    range.End.Line == row.Line ? range.End.Column : row.End, Colors.Selection);
                if (range.End.Line > row.Line && row.End == snapshot.GetLineLength(row.Line))
                    dc.DrawRectangle(Colors.Selection, null, new Rect(Left + row.X(row.End), y, layouts.CellWidth, LineHeight));
            }

            row.Layout.Draw(dc, new(Left + row.Origin, y + Math.Max(0, (LineHeight - row.Layout.Height) / 2)), InvertAxes.None);
            if (diagnostics is { } issues)
            {
                for (int k = issues.FirstCandidate(start); k < issues.Items.Length; k++)
                {
                    var issue = issues.Items[k];
                    if (issue.Span.Start > end) break;
                    var ink = Colors.Severity(issue.Severity);
                    if (issue.Span.Length == 0)
                        dc.DrawRectangle(ink, null, new Rect(Left + row.X(issue.Span.Start - basis), y + LineHeight - 3, 5, 2));
                    foreach (var bounds in row.Bounds(issue.Span.Start - basis, issue.Span.End - basis))
                        dc.DrawRectangle(ink, null, new Rect(Left + row.Origin + bounds.X, y + LineHeight - 3, bounds.Width, 1.5));
                }
                if ((!IsComposing || i != caretRow) && row.End == snapshot.GetLineLength(row.Line) &&
                    issues.OnLine(row.Line).Primary is >= 0 and var index)
                {
                    double x = Left + row.Origin + row.Layout.WidthIncludingTrailingWhitespace + 2 * layouts.CellWidth;
                    if (x >= Gutter && width - x > 80)
                    {
                        var issue = issues.Items[index];
                        var message = Label(issue.Message[..Math.Min(issue.Message.Length, 256)].ReplaceLineEndings(" "),
                            Colors.Severity(issue.Severity));
                        message.MaxTextWidth = width - x - 5;
                        message.MaxLineCount = 1;
                        message.Trimming = TextTrimming.CharacterEllipsis;
                        dc.DrawText(message, new(x, y + (LineHeight - message.Height) / 2));
                    }
                }
            }
            if (IsKeyboardFocused)
            {
                for (int k = lo; k < limit; k++)
                {
                    if (k == PrimaryIndex && IsComposing) continue;
                    var point = ranges[k].Caret;
                    if (visual.IndexOf(point, trailing && k == PrimaryIndex) != i) continue;
                    dc.DrawRectangle(Colors.Accent, null, new Rect(Left + row.X(point.Column), y + 2, 1.7, LineHeight - 4));
                }
            }
            if (i == caretRow && composing is { CompositionText.Length: > 0 }) DrawPreedit(dc, y, composing.CompositionText);
            dc.Pop();
        }
        dc.Pop();
    }

    private void DrawPreedit(DrawingContext dc, double y, string text)
    {
        var label = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            LineLayouts.Face, FontSize, Colors.Ink, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double length = label.WidthIncludingTrailingWhitespace;
        double x = Math.Min(CaretRect.X, width - length - 2);
        dc.DrawRectangle(Colors.Paper, null, new Rect(x, y, length + 2, LineHeight));
        dc.DrawText(label, new Point(x, y + Math.Max(0, (LineHeight - label.Height) / 2)));
        dc.DrawRectangle(Colors.Accent, null, new Rect(x, y + LineHeight - 2, length, 1));
        dc.DrawRectangle(Colors.Accent, null, new Rect(x + length, y + 2, 1.5, LineHeight - 4));
    }

    private FormattedText Label(string text, Brush brush) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        LineLayouts.Face, FontSize * .86, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
