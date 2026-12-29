using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using EditorKit.Core;
using TextChange = EditorKit.Core.TextChange;

namespace EditorKit.Wpf;

/// <summary>Native WPF view of a shared document. Owns selection, scrolling and language requests while loaded.</summary>
public sealed partial class CodeEditor : FrameworkElement
{
    /// <summary>Binding for <see cref="Document"/>.</summary>
    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(
        nameof(Document), typeof(EditorDocument), typeof(CodeEditor),
        new PropertyMetadata(null, (o, _) => ((CodeEditor)o).Reconnect()));

    /// <summary>Binding for <see cref="LanguageServices"/>. FrameworkElement.Language remains the text culture.</summary>
    public static readonly DependencyProperty LanguageServicesProperty = DependencyProperty.Register(
        nameof(LanguageServices), typeof(EditorLanguage), typeof(CodeEditor),
        new PropertyMetadata(null, (o, _) => ((CodeEditor)o).ChangeLanguage()));

    /// <summary>Binding for <see cref="FontSize"/>.</summary>
    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(CodeEditor), new PropertyMetadata(15d, MetricsChanged),
        value => (double)value is >= 6 and <= 96);

    /// <summary>Binding for <see cref="TabSize"/>.</summary>
    public static readonly DependencyProperty TabSizeProperty = DependencyProperty.Register(
        nameof(TabSize), typeof(int), typeof(CodeEditor), new PropertyMetadata(4, MetricsChanged),
        value => (int)value is >= 1 and <= 32);

    /// <summary>Binding for <see cref="ShowLineNumbers"/>.</summary>
    public static readonly DependencyProperty ShowLineNumbersProperty = DependencyProperty.Register(
        nameof(ShowLineNumbers), typeof(bool), typeof(CodeEditor), new PropertyMetadata(true, MetricsChanged));

    /// <summary>Binding for <see cref="WrapLines"/>.</summary>
    public static readonly DependencyProperty WrapLinesProperty = DependencyProperty.Register(
        nameof(WrapLines), typeof(bool), typeof(CodeEditor), new PropertyMetadata(false, MetricsChanged));

    /// <summary>Binding for <see cref="IsDarkTheme"/>.</summary>
    public static readonly DependencyProperty IsDarkThemeProperty = DependencyProperty.Register(
        nameof(IsDarkTheme), typeof(bool), typeof(CodeEditor), new PropertyMetadata(false, MetricsChanged));

    /// <summary>Assign the same document to multiple views. Null disconnects the view.</summary>
    public EditorDocument? Document
    {
        get => (EditorDocument?)GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    /// <summary>Host-supplied language context. Change the instance to switch contexts.</summary>
    public EditorLanguage? LanguageServices
    {
        get => (EditorLanguage?)GetValue(LanguageServicesProperty);
        set => SetValue(LanguageServicesProperty, value);
    }

    /// <summary>Text size in device-independent pixels, from 6 to 96.</summary>
    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    /// <summary>Tab width and indentation size, from 1 to 32.</summary>
    public int TabSize
    {
        get => (int)GetValue(TabSizeProperty);
        set => SetValue(TabSizeProperty, value);
    }

    /// <summary>Show line numbers and fold markers.</summary>
    public bool ShowLineNumbers
    {
        get => (bool)GetValue(ShowLineNumbersProperty);
        set => SetValue(ShowLineNumbersProperty, value);
    }

    /// <summary>Wrap logical lines to the current viewport without changing the text.</summary>
    public bool WrapLines
    {
        get => (bool)GetValue(WrapLinesProperty);
        set => SetValue(WrapLinesProperty, value);
    }

    /// <summary>Use the dark palette instead of the light palette.</summary>
    public bool IsDarkTheme
    {
        get => (bool)GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    /// <summary>Whether there is no writable document.</summary>
    public bool IsReadOnly => Document?.IsReadOnly != false;
    /// <summary>Active endpoint of the primary selection.</summary>
    public TextPoint Caret => session?.Caret ?? default;
    /// <summary>Fixed endpoint of the primary selection.</summary>
    public TextPoint Anchor => session?.Anchor ?? default;
    /// <summary>Text of the primary selection.</summary>
    public string SelectedText => session?.SelectedText ?? "";
    /// <summary>Current ranges in source order. Empty when detached.</summary>
    public ImmutableArray<EditorSelection> Selections => session?.Selections ?? [];
    /// <summary>Primary range index, or -1 when detached.</summary>
    public int PrimaryIndex => session?.PrimaryIndex ?? -1;
    /// <summary>Number of rows after wrapping and folding.</summary>
    public int VisualLineCount => visual.Count;
    /// <summary>First logical line currently visible.</summary>
    public int FirstVisibleLine => visual.Count == 0 ? 0 : visual[FirstRow].Line;
    /// <summary>Number of native text layouts retained by this viewport.</summary>
    public int CachedLines => layouts?.Count ?? 0;
    /// <summary>Raised on the view thread after editing or moving the selection.</summary>
    public event EventHandler? SelectionChanged;

    private readonly VisualLines visual = new();
    private readonly VisualCollection children;
    private readonly ScrollBar vertical = new() { Orientation = Orientation.Vertical, Cursor = Cursors.Arrow };
    private readonly ScrollBar horizontal = new() { Orientation = Orientation.Horizontal, Cursor = Cursors.Arrow };
    private readonly ViewAnalysis analysisState;
    private LineLayouts? layouts;
    private EditorSession? session;
    private bool attached;
    private bool trailing;
    private const double Top = 9;
    private double width, height;
    private double LineHeight => Math.Ceiling(FontSize * 1.6);
    private double Gutter => !ShowLineNumbers || session is null ? 12 :
        34 + layouts!.CellWidth * Math.Max(2, session.Document.LineCount.ToString().Length);
    private int FirstRow => Math.Clamp((int)(vertical.Value / LineHeight), 0, visual.Count - 1);
    private int CaretRow => visual.IndexOf(Caret, trailing);
    private double Y(int row) => Top + row * LineHeight - vertical.Value;
    private double Left => Gutter - horizontal.Value;
    /// <summary>Optional native color overrides for this view.</summary>
    public static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
        nameof(Palette), typeof(EditorPalette), typeof(CodeEditor), new PropertyMetadata(null, MetricsChanged));
    /// <summary>Optional color overrides. Null follows IsDarkTheme.</summary>
    public EditorPalette? Palette
    {
        get => (EditorPalette?)GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    /// <summary>Font family for text measurement and rendering.</summary>
    public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
        nameof(FontFamily), typeof(FontFamily), typeof(CodeEditor),
        new PropertyMetadata(new FontFamily("Consolas"), MetricsChanged), value => value is FontFamily);
    /// <summary>Use a monospaced font for accurate long-line scrolling.</summary>
    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    private Typeface face = new("Consolas");
    private EditorPalette Colors => Palette ?? (IsDarkTheme ? EditorPalette.Dark : EditorPalette.Light);

    /// <summary>Construct a standalone view with an empty document.</summary>
    public CodeEditor()
    {
        Focusable = true;
        Cursor = Cursors.IBeam;
        ClipToBounds = true;
        var resources = new ResourceDictionary
        {
            Source = new Uri("/EditorKit.Wpf;component/ScrollBars.xaml", UriKind.Relative)
        };
        vertical.Template = horizontal.Template = (ControlTemplate)resources["ScrollTrack"];
        children = new(this) { vertical, horizontal, popup };
        vertical.ValueChanged += (_, _) => Scrolled();
        horizontal.ValueChanged += (_, _) => Scrolled();
        analysisState = new(action => Dispatcher.BeginInvoke(action));
        analysisState.Changed += AnalysisUpdated;
        analysisState.Failed += ReportFailure;
        TextCompositionManager.AddTextInputStartHandler(this, CompositionUpdated);
        TextCompositionManager.AddTextInputUpdateHandler(this, CompositionUpdated);
        IsEnabledChanged += (_, _) => { if (!IsEnabled) CancelComposition(); };
        Loaded += (_, _) => { attached = true; Reconnect(); };
        Unloaded += (_, _) => { attached = false; Reconnect(); };
        SetCurrentValue(DocumentProperty, new EditorDocument());
    }

    private void Reconnect()
    {
        CancelComposition();
        AutomationPeerForView?.DetachRanges();
        ClosePopup();
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (session is not null)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            columnOrigin = null;
            session.Document.Changed -= DocumentChanged;
            session.Dispose();
            session = null;
        }
        visual.ClearFolds();
        if (layouts is not null)
        {
            visual.Configure(null, 0, layouts, null);
            layouts.Dispose();
            layouts = null;
        }
        trailing = false;
        matches = null;
        vertical.Value = horizontal.Value = 0;
        if (attached && Document is { } doc)
        {
            session = new(doc);
            doc.Changed += DocumentChanged;
            ResizeText();
        }
        ChangeLanguage();
        InvalidateArrange();
        if (session is not null) NotifyAutomation(textChanged: true);
    }

    private void ChangeLanguage()
    {
        session?.EndSnippet();
        ClosePopup();
        visual.ClearFolds();
        UpdateViewport(RenderSize);
        layouts?.Discard();
        analysisState.Request(session?.Document, LanguageServices?.Analyzer, false);
        InvalidateVisual();
    }

    private void DocumentChanged(TextChange change)
    {
        if (session is null || session.Document.Snapshot != change.After) return;
        CancelComposition();
        ClosePopup();
        matches = null;
        trailing = false;
        int last = change.Before.LineCount != change.After.LineCount || WrapLines || visual.HasCollapsed
            ? int.MaxValue : Math.Max(change.OldEnd.Line, change.NewEnd.Line);
        layouts!.Discard(visual.First(change.Start.Line), last);
        visual.Edited(change);
        UpdateViewport(RenderSize, change);
        AutomationPeerForView?.Translate(change);
        analysisState.Request(session.Document, LanguageServices?.Analyzer, true);
        InvalidateVisual();
        NotifyAutomation(textChanged: true);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void MetricsChanged(DependencyObject source, DependencyPropertyChangedEventArgs change) =>
        ((CodeEditor)source).ResizeText(change.Property == FontSizeProperty ? (double)change.OldValue : null);

    /// <inheritdoc/>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ResizeText();
    }

    private void ResizeText(double? previousFont = null)
    {
        if (session is null) return;
        double oldHeight = previousFont is { } size ? Math.Ceiling(size * 1.6) : LineHeight;
        double top = vertical.Value / oldHeight;
        var anchor = visual.Count == 0 ? default : visual[Math.Min((int)top, visual.Count - 1)];
        double left = layouts is null ? 0 : horizontal.Value / layouts.CellWidth;
        layouts?.Dispose();
        face = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        layouts = new(FontSize, VisualTreeHelper.GetDpi(this).PixelsPerDip, Colors, TabSize, face);
        vertical.Foreground = horizontal.Foreground = Colors.Muted;
        vertical.Background = horizontal.Background = Colors.Paper;
        UpdateViewport(RenderSize, metricsChanged: true);
        if (visual.Count > 0)
        {
            int row = visual.IndexOf(new(anchor.Line, anchor.Start));
            vertical.Value = Math.Min(vertical.Maximum, (row + top - Math.Floor(top)) * LineHeight);
            horizontal.Value = Math.Min(horizontal.Maximum, left * layouts.CellWidth);
        }
        ClosePopup();
        InvalidateVisual();
    }

    /// <inheritdoc/>
    protected override int VisualChildrenCount => children.Count;
    /// <inheritdoc/>
    protected override Visual GetVisualChild(int index) => children[index];

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        vertical.Measure(availableSize);
        horizontal.Measure(availableSize);
        popup.Measure(new(Math.Min(420, availableSize.Width), Math.Min(250, availableSize.Height)));
        return new(120, 64);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        UpdateViewport(finalSize);
        vertical.Arrange(new(width, 0, finalSize.Width - width, height));
        horizontal.Arrange(new(0, height, width, finalSize.Height - height));
        if (popup.Visibility == Visibility.Visible) ArrangePopup();
        return finalSize;
    }

    private void UpdateViewport(Size size, TextChange? change = null, bool metricsChanged = false)
    {
        width = Math.Max(0, size.Width - SystemParameters.VerticalScrollBarWidth);
        height = Math.Max(0, size.Height - SystemParameters.HorizontalScrollBarHeight);
        if (session is null || layouts is null)
        {
            horizontal.Visibility = vertical.Visibility = Visibility.Hidden;
            return;
        }
        int columns = WrapLines && width > Gutter ? Math.Max(1, (int)((width - Gutter - 4) / layouts.CellWidth)) : 0;
        if (visual.Configure(session.Document.Snapshot, columns, layouts, change, metricsChanged)) layouts.Discard();
        double extent = WrapLines ? 0 : Gutter + session.Document.LongestLine * layouts.CellWidth + 18;
        SetRange(horizontal, extent, width, 3 * layouts.CellWidth);
        SetRange(vertical, visual.Count * LineHeight + 2 * Top, height, LineHeight);
    }

    private static void SetRange(ScrollBar bar, double extent, double viewport, double step)
    {
        bar.ViewportSize = viewport;
        bar.Maximum = Math.Max(0, extent - viewport);
        if (bar.Value > bar.Maximum) bar.Value = bar.Maximum;
        bar.SmallChange = step;
        bar.LargeChange = viewport;
        bar.Visibility = bar.Maximum > 0 ? Visibility.Visible : Visibility.Hidden;
    }

    private void Scrolled()
    {
        ClosePopup();
        InvalidateVisual();
    }

    private LineLayouts.Row Row(int index) =>
        layouts!.Get(session!.Document, visual[index], horizontal.Value, width, Analysis);

    /// <summary>Primary caret rectangle, local to the control in device-independent pixels.</summary>
    public Rect CaretRect => visual.Count == 0 ? default :
        new(Left + Row(CaretRow).X(Caret.Column), Y(CaretRow) + 2, 1.5, LineHeight - 4);

    private double TextLeft => Left;
    private int RowAt(double y) => Math.Clamp((int)Math.Floor((y - Y(0)) / LineHeight), 0, visual.Count - 1);
    private TextPoint Hit(int index, double x) =>
        session!.Document.Clamp(new(visual[index].Line, Row(index).Column(x)));

    /// <summary>Hit test a local position using the same shaped text used for drawing.</summary>
    public TextPoint PointAt(Point position)
    {
        if (session is null || visual.Count == 0) return default;
        return Hit(RowAt(position.Y), position.X - Left);
    }

    /// <summary>Bring a logical line to the top without moving the caret.</summary>
    public void ScrollToLine(int line)
    {
        if (session is null) return;
        line = Math.Clamp(line, 0, session.Document.LineCount - 1);
        if (visual.Reveal(line)) UpdateViewport(RenderSize);
        vertical.Value = visual.First(line) * LineHeight;
    }

    /// <summary>Toggle a fold, declining to hide any secondary selection.</summary>
    public bool ToggleFold(int line)
    {
        if (session is null || !visual.Toggle(line)) return false;
        ClosePopup();
        UpdateViewport(RenderSize);
        bool Hidden(TextPoint p) => visual[visual.IndexOf(p)].Line != p.Line;
        if (Selections.Any(r => Hidden(r.Anchor) || Hidden(r.Caret)))
        {
            if (Selections.Length > 1)
            {
                visual.Toggle(line);
                UpdateViewport(RenderSize);
                return false;
            }
            session.MoveTo(new(line, session.Document.GetLineLength(line)));
            Reveal();
        }
        InvalidateVisual();
        return true;
    }

    private void Reveal(bool atEnd = false, int issue = -1)
    {
        if (session is null || visual.Count == 0) return;
        CancelComposition();
        ClosePopup();
        focusedIssue = issue;
        trailing = atEnd;
        if (visual.HasCollapsed)
        {
            bool changed = false;
            foreach (var range in Selections)
                changed |= visual.Reveal(range.Anchor.Line) | visual.Reveal(range.Caret.Line);
            if (changed) UpdateViewport(RenderSize);
        }
        var caret = CaretRect;
        if (caret.Top < Top) vertical.Value = CaretRow * LineHeight;
        else if (caret.Bottom > height) vertical.Value += caret.Bottom - height + Top;
        if (!WrapLines)
        {
            if (caret.Left < Gutter) horizontal.Value = Math.Max(0, horizontal.Value + caret.Left - Gutter - 6);
            else if (caret.Right > width)
            {
                double target = horizontal.Value + caret.Right - width + 10;
                horizontal.Maximum = Math.Max(horizontal.Maximum, target);
                horizontal.Value = target;
            }
        }
        InvalidateVisual();
        NotifyAutomation(textChanged: false);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
}
