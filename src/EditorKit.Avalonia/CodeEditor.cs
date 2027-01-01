using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using EditorKit.Core;

namespace EditorKit.Avalonia;

/// <summary>Draws a viewport of a shared document. Each control owns its scroll offsets and selection.</summary>
public sealed partial class CodeEditor : Control
{
    /// <summary>Avalonia binding for <see cref="Document"/>.</summary>
    public static readonly StyledProperty<EditorDocument?> DocumentProperty =
        AvaloniaProperty.Register<CodeEditor, EditorDocument?>(nameof(Document));
    /// <summary>Avalonia binding for <see cref="FontSize"/>.</summary>
    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<CodeEditor, double>(nameof(FontSize), 15, validate: size => size is >= 6 and <= 96);

    /// <summary>Avalonia binding for <see cref="WrapLines"/>.</summary>
    public static readonly StyledProperty<bool> WrapLinesProperty =
        AvaloniaProperty.Register<CodeEditor, bool>(nameof(WrapLines));
    /// <summary>Avalonia binding for <see cref="ShowLineNumbers"/>.</summary>
    public static readonly StyledProperty<bool> ShowLineNumbersProperty =
        AvaloniaProperty.Register<CodeEditor, bool>(nameof(ShowLineNumbers), true);
    /// <summary>Avalonia binding for <see cref="TabSize"/>.</summary>
    public static readonly StyledProperty<int> TabSizeProperty =
        AvaloniaProperty.Register<CodeEditor, int>(nameof(TabSize), 4, validate: size => size is >= 1 and <= 32);

    private const double PaddingTop = 12;
    private const double Track = 12;
    private readonly ScrollBar vertical = Bar(Orientation.Vertical);
    private readonly ScrollBar horizontal = Bar(Orientation.Horizontal);
    private readonly LineLayouts layouts = new();
    private readonly Cursor textCursor = new(StandardCursorType.Ibeam);
    private readonly Cursor actionCursor = new(StandardCursorType.Hand);
    private readonly Func<int, int, int, IEnumerable<Highlight>> tokenColors;
    private InputClient input;
    private TopLevel? topLevel;
    private readonly VisualLines visual = new();
    private bool trailing;
    private SearchResults? matches;
    private EditorSession? session;
    private Func<string, IEnumerable<Highlight>>? highlighter;
    private bool attached;
    private double viewportWidth;
    private double viewportHeight;

    /// <summary>Create a native view with an empty editable document.</summary>
    public CodeEditor()
    {
        Focusable = true;
        FocusAdorner = null;
        ClipToBounds = true;
        Cursor = textCursor;
        LogicalChildren.Add(vertical);
        LogicalChildren.Add(horizontal);
        VisualChildren.Add(vertical);
        VisualChildren.Add(horizontal);
        input = new(this);
        tokenColors = Highlights;
        InitializeLanguage();
        SetCurrentValue(DocumentProperty, new EditorDocument());
        TextInputMethodClientRequested += (_, e) =>
        {
            if (session?.Document.IsReadOnly == false && IsEffectivelyEnabled) e.Client = input;
        };
        vertical.ValueChanged += (_, _) => ScrollChanged();
        horizontal.ValueChanged += (_, _) => ScrollChanged();
        ActualThemeVariantChanged += (_, _) => { ClosePopup(); RefreshStyles(); };
    }

    /// <summary>Share an instance between views, or assign a read-only revision for a stable comparison.</summary>
    public EditorDocument? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    /// <summary>Code font size in device-independent pixels, from 6 to 96.</summary>
    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    /// <summary>Wrap to the viewport without inserting physical line breaks.</summary>
    public bool WrapLines
    {
        get => GetValue(WrapLinesProperty);
        set => SetValue(WrapLinesProperty, value);
    }

    /// <summary>Show logical line numbers and folding controls.</summary>
    public bool ShowLineNumbers
    {
        get => GetValue(ShowLineNumbersProperty);
        set => SetValue(ShowLineNumbersProperty, value);
    }

    /// <summary>Number of spaces per indentation level, from 1 to 32. Does not rewrite existing tabs.</summary>
    public int TabSize
    {
        get => GetValue(TabSizeProperty);
        set => SetValue(TabSizeProperty, value);
    }

    /// <summary>Assign after attachment using the current snapshot. An edit or document switch clears highlights.</summary>
    public SearchResults? Matches
    {
        get => matches;
        set
        {
            if (value is not null && value.Snapshot != Document?.Snapshot)
                throw new ArgumentException("These matches belong to a different revision.", nameof(value));
            matches = value;
            InvalidateVisual();
        }
    }

    /// <summary>Optional line-local colors when analysis supplies no tokens. Runs on the UI thread for lines up to 4096 units.</summary>
    public Func<string, IEnumerable<Highlight>>? Highlighter
    {
        get => highlighter;
        set { highlighter = value; RefreshStyles(); }
    }

    /// <summary>Current logical insertion point in this view.</summary>
    public TextPoint Caret => session?.Caret ?? default;
    /// <summary>Fixed endpoint of the selection.</summary>
    public TextPoint Anchor => session?.Anchor ?? default;
    /// <summary>Count of visible and off-screen rows after wrapping and folding.</summary>
    public int VisualLineCount => visual.Count;
    /// <summary>Zero-based logical line at the top of this viewport.</summary>
    public int FirstVisibleLine => visual.Count == 0 ? 0 : visual[FirstRow].Line;
    /// <summary>True for a pinned revision or an absent document.</summary>
    public bool IsReadOnly => Document?.IsReadOnly != false;
    /// <summary>Copy the primary selection, or return an empty string.</summary>
    public string SelectedText => session?.SelectedText ?? "";
    /// <summary>Number of retained visual row layouts, not document lines.</summary>
    public int CachedLines => layouts.Count;
    /// <summary>CPU time for the last rendered viewport, excluding display latency.</summary>
    public double LastDrawMilliseconds { get; private set; }
    /// <summary>Monotonic timestamp at the end of the last viewport draw. Not a display presentation fence.</summary>
    public long LastDrawTimestamp { get; private set; }
    /// <summary>Raised on selection movement or a document edit. Read current endpoints on the UI thread.</summary>
    public event EventHandler? SelectionChanged;

    private double RowHeight => Math.Ceiling(FontSize * 1.6);
    private double Gutter => ShowLineNumbers
        ? Math.Max(3, (Document?.LineCount ?? 1).ToString().Length) * layouts.CellWidth + 32 : 12;
    private int FirstRow => Math.Clamp((int)(vertical.Value / RowHeight), 0, Math.Max(0, visual.Count - 1));
    private int CaretRow => visual.IndexOf(Caret, trailing);
    private double TextLeft => Gutter - horizontal.Value;
    private double Y(int line) => PaddingTop + line * RowHeight - vertical.Value;
    /// <summary>Binding for the per-view editor colors.</summary>
    public static readonly StyledProperty<EditorPalette?> PaletteProperty =
        AvaloniaProperty.Register<CodeEditor, EditorPalette?>(nameof(Palette));
    /// <summary>Null follows the native theme variant.</summary>
    public EditorPalette? Palette
    {
        get => GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    /// <summary>Binding for the text font.</summary>
    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<CodeEditor, FontFamily>(nameof(FontFamily), LineLayouts.DefaultFamily,
            validate: family => family is { Name.Length: > 0 });
    /// <summary>Use a monospaced font for accurate long-line scrolling.</summary>
    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    private EditorPalette Colors => Palette ?? (ActualThemeVariant == ThemeVariant.Light ? EditorPalette.Light : EditorPalette.Dark);

    private static ScrollBar Bar(Orientation orientation) => new()
    {
        Orientation = orientation, AllowAutoHide = false, Focusable = false,
        Visibility = ScrollBarVisibility.Visible, Cursor = Cursor.Default
    };

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not null) topLevel.ScalingChanged += ScalingChanged;
        BindDocument();
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        if (topLevel is not null) topLevel.ScalingChanged -= ScalingChanged;
        topLevel = null;
        BindDocument();
        base.OnDetachedFromVisualTree(e);
    }

    private void ScalingChanged(object? sender, EventArgs e)
    {
        RefreshStyles();
        input.Remeasure();
        InvalidateArrange();
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty && attached) BindDocument();
        if (change.Property == PaletteProperty)
        {
            ClosePopup();
            popup.Palette = Palette;
            RefreshStyles();
        }
        if (change.Property == ShowInlineDiagnosticsProperty) InvalidateVisual();
        if (change.Property == LanguageProperty && attached)
        {
            layouts.SetHints();
            AnalyzeDocument(editing: false);
            UpdateViewport(Bounds.Size);
        }
        if (attached && (change.Property == FontFamilyProperty || change.Property == FontSizeProperty || change.Property == WrapLinesProperty ||
                         change.Property == ShowLineNumbersProperty))
        {
            ClosePopup();
            var oldHeight = change.Property == FontSizeProperty
                ? Math.Ceiling(change.GetOldValue<double>() * 1.6) : RowHeight;
            var left = layouts.CellWidth > 0 ? horizontal.Value / layouts.CellWidth : 0;
            bool follow = visual.Count > 0 && CaretRow * oldHeight >= vertical.Value &&
                          CaretRow * oldHeight < vertical.Value + viewportHeight - PaddingTop &&
                          CaretRect.X >= Gutter && CaretRect.Right <= viewportWidth;
            int row = Math.Clamp((int)(vertical.Value / oldHeight), 0, Math.Max(0, visual.Count - 1));
            var top = visual.Count == 0 ? default : visual[row];
            UpdateViewport(Bounds.Size);
            if (visual.Count > 0)
                vertical.Value = visual.IndexOf(new(top.Line, top.Start)) * RowHeight;
            horizontal.Value = left * layouts.CellWidth;
            input.Remeasure();
            if (follow) Reveal();
            InvalidateArrange();
            InvalidateVisual();
        }
    }

    private void BindDocument()
    {
        layouts.SetHints();
        input.Cancel();
        input = new(this);
        if (session is not null)
        {
            session.Document.Changed -= DocumentChanged;
            session.Dispose();
            session = null;
        }
        ResetNavigation();
        visual.Configure(null, 0, layouts, null);
        layouts.Clear();
        if (attached && Document is { } doc)
        {
            session = new(doc);
            doc.Changed += DocumentChanged;
        }
        vertical.Value = horizontal.Value = 0;
        AnalyzeDocument(editing: false);
        UpdateViewport(Bounds.Size);
        if (attached && IsFocused)
            RaiseEvent(new TextInputMethodClientRequeryRequestedEventArgs
                { RoutedEvent = InputMethod.TextInputMethodClientRequeryRequestedEvent });
        InvalidateArrange();
        InvalidateVisual();
    }

    private void ResetNavigation()
    {
        EndSelection();
        occurrenceRequest?.Cancel();
        occurrences = matches = null;
        desiredXs = null;
        stackX = null;
        trailing = false;
    }

    private void DocumentChanged(TextChange change)
    {
        layouts.SetHints();
        ResetNavigation();
        // A changed line count shifts all subsequent cached line indices.
        var last = change.Before.LineCount == change.After.LineCount
            ? Math.Max(change.OldEnd.Line, change.NewEnd.Line)
            : int.MaxValue;
        if (WrapLines || visual.HasCollapsed) layouts.Discard(visual.First(change.Start.Line), int.MaxValue);
        else layouts.Discard(change.Start.Line, last);
        visual.Edited(change);
        AnalyzeDocument(editing: true);
        UpdateViewport(Bounds.Size, change);
        input.TextChanged();
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Optional marker on the first visible row of a logical line. InvalidateVisual after changing data.</summary>
    public Func<TextSnapshot, int, IBrush?>? GutterMarker { get; set; }

    /// <summary>Discard cached layouts after changing host colorizer settings.</summary>
    public void RefreshStyles()
    {
        layouts.Clear();
        InvalidateVisual();
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        vertical.Measure(availableSize);
        horizontal.Measure(availableSize);
        if (popup.IsVisible) popup.Measure(new Size(Math.Max(0, availableSize.Width - Track - 8), availableSize.Height));
        return new Size(120, 64);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        UpdateViewport(finalSize);
        vertical.Arrange(new Rect(viewportWidth, 0, Track, viewportHeight));
        horizontal.Arrange(new Rect(0, viewportHeight, viewportWidth, Track));
        ArrangePopup();
        return finalSize;
    }

    private void UpdateViewport(Size size, TextChange? change = null)
    {
        if (!attached || size.Width <= 0 || size.Height <= 0) return;
        bool metricsChanged = layouts.Resize(FontSize, FontFamily);
        viewportWidth = Math.Max(0, size.Width - Track);
        viewportHeight = Math.Max(0, size.Height - Track);
        int columns = WrapLines ? Math.Max(1, (int)((viewportWidth - Gutter - 4) / layouts.CellWidth)) : 0;
        if (visual.Configure(Document?.Snapshot, columns, layouts, change, metricsChanged)) layouts.Clear();
        var height = visual.Count * RowHeight + 2 * PaddingTop;
        var width = WrapLines ? 0 : (Document?.LongestLine ?? 0) * layouts.CellWidth + Gutter + 18;
        SetRange(vertical, height, viewportHeight, RowHeight);
        SetRange(horizontal, width, viewportWidth, layouts.CellWidth * 3);
    }

    private static void SetRange(ScrollBar bar, double extent, double viewport, double step)
    {
        bar.ViewportSize = viewport;
        bar.Maximum = Math.Max(0, extent - viewport);
        bar.SmallChange = step;
        bar.LargeChange = viewport;
        bar.IsVisible = bar.Maximum > 0;
    }

    private void ScrollChanged()
    {
        ClosePopup();
        InvalidateVisual();
        input.Moved();
    }

    internal void SetHints(IEnumerable<(int Offset, string Text)>? items)
    {
        layouts.SetHints(Document, items);
        InvalidateVisual();
    }

    private LineLayouts.Row Row(VisualLine segment) =>
        layouts.Get(session!.Document, segment, horizontal.Value, viewportWidth, Colors.Ink, Highlighter,
            Analysis is { Tokens.IsEmpty: false } ? tokenColors : null, viewportWidth - Gutter - 4);

    /// <summary>Caret bounds relative to the control in device-independent pixels.</summary>
    public Rect CaretRect
    {
        get
        {
            if (session is null || visual.Count == 0) return default;
            int index = CaretRow;
            return new(TextLeft + Row(visual[index]).X(Caret.Column), Y(index) + 2, 1.6, RowHeight - 4);
        }
    }

    private int RowAt(double y) =>
        Math.Clamp((int)Math.Floor((y - Y(0)) / RowHeight), 0, visual.Count - 1);

    private TextPoint Hit(int index, double x)
    {
        var segment = visual[index];
        int column = Row(segment).ColumnAt(x);
        return session!.Document.Clamp(new(segment.Line, column));
    }

    /// <summary>Map a local position through scrolling, wrapping and text shaping.</summary>
    public TextPoint PointAt(Point point) => session is null || visual.Count == 0
        ? default : Hit(RowAt(point.Y), point.X - TextLeft);

    /// <summary>Select a range after attachment and reveal its active end.</summary>
    public void Select(TextPoint anchor, TextPoint caret)
    {
        session?.Select(anchor, caret);
        Reveal();
    }

    /// <summary>Reveal a logical line without moving the caret, expanding enclosing folds if needed.</summary>
    public void ScrollToLine(int line)
    {
        if (session is null || visual.Count == 0) return;
        if (visual.Reveal(line)) UpdateViewport(Bounds.Size);
        vertical.Value = visual.First(Math.Clamp(line, 0, session.Document.LineCount - 1)) * RowHeight;
    }

    /// <summary>Toggle a fold starting at this zero-based line. False when there is no fold here.</summary>
    public bool ToggleFold(int line)
    {
        if (session is null || !visual.Toggle(line)) return false;
        ClosePopup();
        UpdateViewport(Bounds.Size);
        if (Selections.Length > 1 && Selections.Any(range =>
                visual[visual.IndexOf(range.Caret)].Line != range.Caret.Line ||
                visual[visual.IndexOf(range.Anchor)].Line != range.Anchor.Line))
        {
            visual.Toggle(line);
            UpdateViewport(Bounds.Size);
            return false;
        }
        if (visual[visual.IndexOf(Caret)].Line != Caret.Line || visual[visual.IndexOf(Anchor)].Line != Anchor.Line)
        {
            session.MoveTo(new(line, session.Document.GetLineLength(line)));
            Reveal();
        }
        InvalidateVisual();
        return true;
    }

    private void Reveal(bool atRowEnd = false, bool keepX = false, int issue = -1)
    {
        if (session is null) return;
        focusedIssue = issue;
        ClosePopup();
        occurrenceRequest?.Cancel();
        if (visual.HasCollapsed)
        {
            bool opened = false;
            foreach (var range in Selections)
            {
                opened |= visual.Reveal(range.Caret.Line) | visual.Reveal(range.Anchor.Line);
                if (!visual.HasCollapsed) break;
            }
            if (opened) UpdateViewport(Bounds.Size);
        }
        trailing = atRowEnd;
        if (!keepX)
        {
            desiredXs = null;
            stackX = null;
        }
        if (viewportHeight > 0 && visual.Count > 0)
        {
            var caret = CaretRect;
            if (caret.Top < PaddingTop) vertical.Value = CaretRow * RowHeight;
            if (caret.Bottom > viewportHeight) vertical.Value += caret.Bottom - viewportHeight + PaddingTop;
            if (caret.Left < Gutter) horizontal.Value += caret.Left - Gutter - 8;
            if (caret.Right > viewportWidth) horizontal.Value += caret.Right - viewportWidth + 12;
        }
        input.Moved();
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public override void Render(DrawingContext context)
    {
        long start = Stopwatch.GetTimestamp();
        var colors = Colors;
        context.FillRectangle(colors.Paper, new Rect(Bounds.Size));
        if (session is null || visual.Count == 0 || viewportHeight <= PaddingTop || viewportWidth <= Gutter) return;

        int first = FirstRow;
        int last = Math.Min(visual.Count - 1, (int)((viewportHeight - Y(0)) / RowHeight));
        layouts.Discard(0, first - 1);
        layouts.Discard(last + 1, int.MaxValue);
        using var clip = context.PushClip(new Rect(0, PaddingTop, viewportWidth, viewportHeight - PaddingTop));
        int caretRow = CaretRow;
        var pair = IsFocused && !IsComposing ? session.MatchingBrackets(Analysis) : null;
        for (int i = first; i <= last; i++)
        {
            var segment = visual[i];
            int line = segment.Line;
            var row = Row(segment);
            var y = Y(i);
            var active = i == caretRow && IsFocused;
            if (active)
                context.FillRectangle(colors.Active, new Rect(0, y, viewportWidth, RowHeight));
            if (ShowLineNumbers && segment.Start == 0)
            {
                if (GutterMarker?.Invoke(session.Document.Snapshot, line) is { } marker)
                    context.FillRectangle(marker, new Rect(1, y + 1, 3, RowHeight - 2));
                using var opacity = context.PushOpacity(active ? .94 : .48);
                row.Number.Draw(context, new Point(Gutter - 19 - row.Number.Width, y + (RowHeight - row.Number.Height) / 2));
                if (visual.CanFold(line))
                {
                    using var mark = layouts.Text(visual.IsCollapsed(line) ? "\u203A" : "\u2304", colors.Ink);
                    mark.Draw(context, new Point(Gutter - 15, y + (RowHeight - mark.Height) / 2));
                }
            }

            if (diagnostics is not null)
                DrawIssueLabel(context, segment, row, y);
            using var textClip = context.PushClip(new Rect(Gutter, y, viewportWidth - Gutter, RowHeight));
            var x = TextLeft + row.Origin;
            if (matches is { Count: > 0 })
                DrawMatches(context, row, line, x, y);
            if (pair is { } brackets)
            {
                Mark(brackets.Left);
                Mark(brackets.Right);
            }
            void Mark(TextPoint point)
            {
                if (point.Line != line || point.Column < row.Start || point.Column >= row.End) return;
                context.FillRectangle(colors.Match, new Rect(TextLeft + row.X(point.Column), y, layouts.CellWidth, RowHeight));
            }
            var ranges = VisibleRanges(row, line);
            foreach (var range in ranges)
            {
                if (range.IsEmpty) continue;
                var from = line == range.Start.Line ? range.Start.Column : 0;
                var to = line == range.End.Line ? range.End.Column : session.Document.GetLineLength(line);
                foreach (var rect in row.Bounds(from, to))
                    context.FillRectangle(colors.Selection, new Rect(x + rect.X, y, rect.Width, RowHeight));
                if (line < range.End.Line && segment.End == to)
                    context.FillRectangle(colors.Selection, new Rect(TextLeft + row.X(to), y, layouts.CellWidth, RowHeight));
            }
            row.Text.Draw(context, new Point(x, y + (RowHeight - row.Text.Height) / 2));
            if (visual.IsCollapsed(line) && row.End == session.Document.GetLineLength(line))
            {
                using var mark = layouts.Text(" \u2026", colors.Accent);
                mark.Draw(context, new Point(TextLeft + row.X(row.End), y + (RowHeight - mark.Height) / 2));
            }
            if (diagnostics is not null) DrawUnderlines(context, segment, row, x, y);
            if (IsFocused && Selections.Length > 1) DrawSecondaryCarets(context, ranges, row, i, y);
            if (active) DrawCaret(context, colors);
        }
        LastDrawTimestamp = Stopwatch.GetTimestamp();
        LastDrawMilliseconds = Stopwatch.GetElapsedTime(start, LastDrawTimestamp).TotalMilliseconds;
    }

    private void DrawMatches(DrawingContext context, LineLayouts.Row row, int line, double x, double y)
    {
        var results = matches!;
        int offset = results.Snapshot.GetOffset(new(line, 0));
        int first = results.FirstIntersecting(offset + row.Start);
        for (int i = first; i < results.Count; i++)
        {
            int from = results.OffsetAt(i) - offset;
            if (from >= row.End) break;
            foreach (var rect in row.Bounds(from, from + results.LengthAt(i)))
                context.FillRectangle(Colors.Match, new Rect(x + rect.X, y, rect.Width, RowHeight));
        }
    }

    private void DrawCaret(DrawingContext context, EditorPalette colors)
    {
        var caret = CaretRect;
        if (input.Preedit.Length > 0)
        {
            using var preview = layouts.Text(input.Preedit, colors.Ink);
            var origin = input.Origin;
            context.FillRectangle(colors.Paper, new Rect(origin.X, caret.Y, preview.WidthIncludingTrailingWhitespace, caret.Height));
            preview.Draw(context, origin);
            context.FillRectangle(colors.Accent, new Rect(origin.X, caret.Bottom, preview.WidthIncludingTrailingWhitespace, 1));
        }
        context.FillRectangle(colors.Accent, IsComposing ? input.CursorRectangle : caret);
    }

}
