using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using EditorKit.Core;

namespace EditorKit.Avalonia;

public sealed partial class CodeEditor
{
    private const double MarkerWidth = 13;
    private DiagnosticIndex? diagnostics => analysisState.Issues;
    private int focusedIssue = -1;

    /// <summary>Avalonia binding for <see cref="ShowInlineDiagnostics"/>.</summary>
    public static readonly StyledProperty<bool> ShowInlineDiagnosticsProperty =
        AvaloniaProperty.Register<CodeEditor, bool>(nameof(ShowInlineDiagnostics), true);

    /// <summary>Show a brief message after the code when space permits. Does not change wrapping or the document.</summary>
    public bool ShowInlineDiagnostics
    {
        get => GetValue(ShowInlineDiagnosticsProperty);
        set => SetValue(ShowInlineDiagnosticsProperty, value);
    }

    /// <summary>The navigated problem, or the first diagnostic covering the primary caret.</summary>
    public Diagnostic? DiagnosticAtCaret => diagnostics is null ? null :
        focusedIssue >= 0 ? diagnostics.Items[focusedIssue] : diagnostics.At(diagnostics.Snapshot.GetOffset(Caret));

    /// <summary>Highest severity in the current analysis, or null if empty or awaiting results.</summary>
    public DiagnosticSeverity? HighestDiagnosticSeverity => diagnostics?.HighestSeverity;

    /// <summary>Visit the next or preceding problem in source order, including ties, wrapping once.</summary>
    public bool GoToNextDiagnostic(bool backwards = false)
    {
        if (diagnostics is null) return false;
        int index = diagnostics.Navigate(diagnostics.Snapshot.GetOffset(Caret), backwards, focusedIssue);
        return GoToDiagnostic(index);
    }

    /// <summary>Navigate to an index in the current analysis. Never apply a fix without acceptance.</summary>
    public bool GoToDiagnostic(int index)
    {
        if (session is null || diagnostics is not { } source || (uint)index >= source.Items.Length ||
            input.Preedit.Length != 0 || source.Snapshot != session.Document.Snapshot) return false;

        session.MoveTo(source.Snapshot.GetPoint(source.Items[index].Span.Start));
        Reveal(issue: index);
        if (diagnostics != source || focusedIssue != index) return false;
        if (IsFocused && !ShowQuickFix()) ShowHover();
        return true;
    }

    private readonly record struct IssueLabel(int Index, bool Marker, TextLayout? Text, Rect Bounds);

    private string FixHeading(Diagnostic issue)
    {
        var segment = visual[CaretRow];
        var label = LabelFor(segment, Row(segment), Y(segment.Index));
        if (label is not { Text: { } text, Index: var index } || diagnostics!.Items[index] != issue ||
            issue.Message.Length > 256 || text.TextLines[0].HasCollapsed || text.TextLines[0].HasOverflowed)
            return issue.Message;
        return string.IsNullOrEmpty(issue.Code) ? issue.Severity.ToString() : $"{issue.Severity}  \u00B7  {issue.Code}";
    }

    // Painting and pointer input share this geometry. A message is never part
    // of the text layout, hit testing of code, or scroll extent.
    private IssueLabel? LabelFor(VisualLine segment, LineLayouts.Row row, double y)
    {
        if (diagnostics is null) return null;
        bool marker = ShowLineNumbers && segment.Start == 0;
        bool inline = ShowInlineDiagnostics && row.End == diagnostics.Snapshot.GetLineLength(segment.Line) &&
                      !visual.IsCollapsed(segment.Line) && (input.Preedit.Length == 0 || CaretRow != segment.Index);
        if (!marker && !inline) return null;

        var (first, count, primary) = diagnostics.OnLine(segment.Line);
        if (primary < 0) return null;
        int index = focusedIssue >= first && focusedIssue < first + count ? focusedIssue : primary;
        var issue = diagnostics.Items[index];
        double left = TextLeft + row.Origin + row.Text.WidthIncludingTrailingWhitespace + layouts.CellWidth * 2;
        double width = Math.Floor(viewportWidth - left - 10);
        if (!inline || left < Gutter + 8 || width < Math.Max(76, FontSize * 5))
            return new(index, marker, null, default);

        var text = row.Message(index, issue.Message, count, FontSize * .88, width, IssuePen(issue).Brush!);
        return new(index, marker, text, new Rect(left, y, Math.Min(width, text.Width), RowHeight));
    }

    private int? DiagnosticHit(Point point)
    {
        if (diagnostics is null || visual.Count == 0 || point.Y < PaddingTop || point.Y >= viewportHeight ||
            point.X >= viewportWidth || point.Y >= Y(visual.Count)) return null;
        int index = RowAt(point.Y);
        var segment = visual[index];
        if (LabelFor(segment, Row(segment), Y(index)) is not { } label) return null;
        return label.Marker && point.X is >= 0 and < MarkerWidth ||
               label.Text is not null && label.Bounds.Contains(point) ? label.Index : null;
    }

    private void DrawIssueLabel(DrawingContext context, VisualLine segment, LineLayouts.Row row, double y)
    {
        if (LabelFor(segment, row, y) is not { } label) return;
        var issue = diagnostics!.Items[label.Index];
        var pen = IssuePen(issue);
        if (label.Marker)
        {
            double cx = MarkerWidth / 2, cy = y + RowHeight / 2;
            context.DrawEllipse(null, pen, new Point(cx, cy), 4.6, 4.6);
            if (issue.Severity == DiagnosticSeverity.Error)
            {
                context.DrawLine(pen, new(cx - 1.7, cy - 1.7), new(cx + 1.7, cy + 1.7));
                context.DrawLine(pen, new(cx - 1.7, cy + 1.7), new(cx + 1.7, cy - 1.7));
            }
            else
            {
                double side = issue.Severity == DiagnosticSeverity.Warning ? 1 : -1;
                context.DrawLine(pen, new(cx, cy - 2.5 * side), new(cx, cy + .5 * side));
                context.DrawEllipse(pen.Brush, null, new Point(cx, cy + 2.1 * side), .8, .8);
            }
        }

        if (label.Text is not { } message) return;
        double x = label.Bounds.Left;
        context.DrawLine(pen, new(x - 7, y + RowHeight * .27), new(x - 7, y + RowHeight * .73));
        using var clip = context.PushClip(new Rect(x, y, viewportWidth - x, RowHeight));
        message.Draw(context, new Point(x, y + (RowHeight - message.Height) / 2));
    }

    private void DrawUnderlines(DrawingContext context, VisualLine segment, LineLayouts.Row row, double x, double y)
    {
        var source = diagnostics!;
        int offset = source.Snapshot.GetOffset(new(segment.Line, 0));
        for (int i = source.FirstCandidate(offset + row.Start); i < source.Items.Length; i++)
        {
            var issue = source.Items[i];
            int from = issue.Span.Start - offset;
            if (from > row.End) break;
            int to = issue.Span.End - offset;
            if (to < row.Start) continue;
            var pen = IssuePen(issue);
            if (from == to)
            {
                if (visual.IndexOf(new(segment.Line, from)) == segment.Index)
                    Underline(TextLeft + row.X(from), layouts.CellWidth, pen);
            }
            else
                foreach (var rect in row.Bounds(from, to)) Underline(x + rect.X, rect.Width, pen);
        }

        void Underline(double left, double width, IPen pen)
        {
            double bottom = y + RowHeight - 2;
            double right = Math.Min(viewportWidth, left + width);
            for (double pos = Math.Max(Gutter, left); pos < right; pos += 4)
            {
                context.DrawLine(pen, new(pos, bottom), new(pos + 2, bottom - 2));
                context.DrawLine(pen, new(pos + 2, bottom - 2), new(pos + 4, bottom));
            }
        }
    }

    private IPen IssuePen(Diagnostic issue)
    {
        var pens = ActualThemeVariant == ThemeVariant.Light ? LightIssues : DarkIssues;
        return pens[issue.Severity switch
        {
            DiagnosticSeverity.Warning => 1,
            DiagnosticSeverity.Information => 2,
            _ => 0
        }];
    }

    private static readonly IPen[] DarkIssues =
        [new Pen(Brush.Parse("#FF8292"), 1.4), new Pen(Brush.Parse("#F3BE69"), 1.4), new Pen(Brush.Parse("#79BBFF"), 1.4)];
    private static readonly IPen[] LightIssues =
        [new Pen(Brush.Parse("#B52838"), 1.4), new Pen(Brush.Parse("#865000"), 1.4), new Pen(Brush.Parse("#1767A0"), 1.4)];
}
