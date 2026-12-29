using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using EditorKit.Avalonia;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow : Window
{
    private readonly Sample[] samples = Sample.Examples();
    private readonly Dictionary<Sample, Button> files = [];
    private readonly DispatcherTimer stats = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Sample current;
    private CodeEditor active;
    private GridLength left = GridLength.Star;
    private GridLength right = GridLength.Star;

    public MainWindow()
    {
        InitializeComponent();
        active = ViewA;
        current = samples[0];
        PaneA.MinWidth = PaneB.MinWidth = 310;
        foreach (var sample in samples) AddSample(sample);
        ConfigureFindBar();
        ConfigureRename();
        PlanButton.Click += (_, _) => TogglePlan();
        CloseInspection.Click += (_, _) => { DismissInspection(); active.Focus(); };
        OccurrenceButton.Click += async (_, _) =>
        {
            active.Focus();
            await active.SelectNextOccurrenceAsync();
        };
        CompleteButton.Click += (_, _) => { active.Focus(); active.ShowCompletions(); };
        FixButton.Click += (_, _) => { active.Focus(); active.ShowQuickFix(); };
        IssuesButton.Click += (_, _) => NextIssue();
        InlineButton.Click += (_, _) =>
        {
            active.ShowInlineDiagnostics = !active.ShowInlineDiagnostics;
            active.Focus();
            RefreshIssues();
        };
        WrapButton.Click += (_, _) =>
        {
            active.WrapLines = !active.WrapLines;
            active.Focus();
            UpdateChrome();
        };
        NumbersButton.Click += (_, _) =>
        {
            active.ShowLineNumbers = !active.ShowLineNumbers;
            active.Focus();
            UpdateChrome();
        };
        BindPane(ViewA, UpA, DownA, ZoomA, TopA, BottomA);
        BindPane(ViewB, UpB, DownB, ZoomB, TopB, BottomB);
        UndoButton.Click += (_, _) => { active.Undo(); active.Focus(); };
        RedoButton.Click += (_, _) => { active.Redo(); active.Focus(); };
        ResetButton.Click += (_, _) =>
        {
            current.Restore();
            PositionViews();
            active.Focus();
        };
        SidebarButton.Classes.Add("current");
        SplitButton.Classes.Add("current");
        PinButton.Click += (_, _) => TogglePin();
        SidebarButton.Click += (_, _) =>
        {
            Sidebar.IsVisible = !Sidebar.IsVisible;
            SidebarButton.Classes.Set("current", Sidebar.IsVisible);
            active.Focus();
        };
        SplitButton.Click += (_, _) => ToggleSplit();
        ThemeButton.Click += (_, _) => ToggleTheme();
        ActualThemeVariantChanged += (_, _) => RefreshIssues();
        stats.Tick += (_, _) => UpdateMetrics();
        Activated += (_, _) => stats.Start();
        Deactivated += (_, _) => stats.Stop();
        Closed += (_, _) => stats.Stop();
        Opened += (_, _) => ActivateSample(current);
    }

    private void AddSample(Sample sample)
    {
        var icon = new TextBlock { Text = sample.Icon, Width = 19, Classes = { "icon" } };
        icon.Bind(TextBlock.ForegroundProperty, icon.GetResourceObservable(sample.Color));
        var button = new Button
        {
            Classes = { "file" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10,
                Children = { icon, new TextBlock { Text = sample.Name } }
            }
        };
        AutomationProperties.SetName(button, sample.Name);
        button.Click += (_, _) => ActivateSample(sample);
        files.Add(sample, button);
        (sample.IsStress ? Stress : Examples).Children.Add(button);
    }

    private void BindPane(CodeEditor view, Button up, Button down, Button zoom, Button top, Button bottom)
    {
        BindEditorMenu(view);
        void Resize(double size)
        {
            view.FontSize = Math.Clamp(size, 9, 30);
            zoom.Content = $"{Math.Round(view.FontSize / 15 * 100)}%";
            up.IsEnabled = view.FontSize < 30;
            down.IsEnabled = view.FontSize > 9;
        }

        Resize(view.FontSize);
        up.Click += (_, _) => { Resize(view.FontSize + 1.5); view.Focus(); };
        down.Click += (_, _) => { Resize(view.FontSize - 1.5); view.Focus(); };
        zoom.Click += (_, _) => { Resize(15); view.Focus(); };
        top.Click += (_, _) => { view.Select(default, default); view.Focus(); };
        bottom.Click += (_, _) =>
        {
            var end = view.Document!.End;
            view.Select(end, end);
            view.Focus();
        };
        view.GotFocus += (_, _) => { active = view; UpdateChrome(); };
        view.SelectionChanged += (_, _) => { if (active == view) UpdateChrome(); };
        view.AnalysisChanged += (_, _) => { if (active == view) RefreshIssues(); };
        view.NavigationRequested += NavigateToSample;
    }

    private static void BindEditorMenu(CodeEditor view)
    {
        var menu = view.ContextMenu = new ContextMenu();
        var pairs = new MenuItem { Header = "Pair brackets", ToggleType = MenuItemToggleType.CheckBox };
        pairs.Click += (_, _) => view.AutoPairBrackets = pairs.IsChecked;
        menu.Items.Add(pairs);
        menu.Items.Add(new Separator());
        Add("Cut", EditorCommand.Cut, () => !view.IsReadOnly && view.Selections.Any(s => s.Anchor != s.Caret));
        Add("Copy", EditorCommand.Copy, () => view.Selections.Any(s => s.Anchor != s.Caret));
        Add("Paste", EditorCommand.Paste, () => !view.IsReadOnly);
        Add("Select all", EditorCommand.SelectAll, () => view.Document?.Length > 0);
        menu.Items.Add(new Separator());
        Add("Format", EditorCommand.Format, () => !view.IsReadOnly && view.Language?.Formatter is not null &&
            view.Selections.Length == 1);
        Add("Quick fix", EditorCommand.QuickFix, () => !view.IsReadOnly &&
            (!view.QuickFixesAtCaret.IsEmpty || view.Language?.CodeActions is not null));

        void Add(string title, EditorCommand command, Func<bool> enabled)
        {
            var item = new MenuItem { Header = title };
            menu.Opening += (_, _) => item.IsEnabled = enabled();
            item.Click += (_, _) => Dispatcher.UIThread.Post(() => { view.Focus(); view.TryExecute(command); });
            menu.Items.Add(item);
        }
    }

    private bool IsPinned => ViewB.Document?.IsReadOnly == true;

    private void TogglePin()
    {
        var (ranges, primary, line) = (ViewB.Selections, ViewB.PrimaryIndex, ViewB.FirstVisibleLine);
        ViewB.Document = IsPinned ? current.Document : EditorDocument.ReadOnly(current.Document.Snapshot);
        if (!ranges.IsEmpty) ViewB.SetSelections(ranges.AsSpan(), primary);
        ViewB.ScrollToLine(line);
        UpdatePinButton();
        active.Focus();
        UpdateChrome();
    }

    private void UpdatePinButton()
    {
        PinButton.Classes.Set("current", IsPinned);
        PinIcon.Text = IsPinned ? "\uE2B5" : "\uE258";
        string action = IsPinned ? "Return to live document" : "Pin revision";
        ToolTip.SetTip(PinButton, action);
        AutomationProperties.SetName(PinButton, action);
    }

    private void ToggleSplit()
    {
        bool show = !PaneB.IsVisible;
        var columns = Panes.ColumnDefinitions;
        if (!show)
        {
            left = columns[0].Width;
            right = columns[2].Width;
            active = ViewA;
            if (IsPinned) TogglePin();
        }
        PaneB.IsVisible = Divider.IsVisible = show;
        columns[0].Width = show ? left : GridLength.Star;
        columns[1].Width = new GridLength(show ? 4 : 0);
        columns[2].Width = show ? right : new GridLength(0);
        SplitButton.Classes.Set("current", show);
        active.Focus();
        UpdateChrome();
    }

    private void ToggleTheme()
    {
        var app = Application.Current!;
        var light = app.RequestedThemeVariant != ThemeVariant.Light;
        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        ThemeIcon.Text = light ? "\uE121" : "\uE17B";
        Highlight();
        active.Focus();
    }

    private void Highlight()
    {
        var colors = new SampleColors(Application.Current!.RequestedThemeVariant == ThemeVariant.Light);
        ViewA.Highlighter = ViewB.Highlighter = current.Language == "TypeScript"
            ? colors.HighlightLine : null;
    }

    private void ActivateSample(Sample sample)
    {
        DismissInspection();
        files[current].Classes.Remove("current");
        current = sample;
        files[current].Classes.Add("current");
        LineEnding.Text = current.Document.NewLine == "\r\n" ? "CRLF" : "LF";
        ViewA.Document = ViewB.Document = current.Document;
        ViewA.Language = ViewB.Language = current.Services;
        UpdatePinButton();
        Highlight();
        PositionViews();
        active.Focus();
        UpdateChrome();
        UpdateMetrics();
    }

    private void PositionViews()
    {
        ViewA.Select(default, default);
        ViewA.ScrollToLine(0);
        if (IsPinned) return;
        var second = new TextPoint(current.SecondLine, 0);
        ViewB.Select(second, second);
        ViewB.ScrollToLine(current.SecondLine);
    }

    private void UpdateChrome()
    {
        var doc = active.Document ?? current.Document;
        PlanButton.IsVisible = current.Name == "products.pg.sql";
        PlanButton.IsEnabled = !current.Document.IsModified;
        RenameButton.IsVisible = active.Language?.Rename is not null;
        RenameButton.IsEnabled = !doc.IsReadOnly && active.Selections.Length == 1;
        FileA.Text = current.Document.IsModified ? current.Name + " *" : current.Name;
        FileB.Text = IsPinned ? $"Pinned · r{ViewB.Document!.Version}" : FileA.Text;
        var caret = active.Caret;
        ActiveView.Text = active == ViewA ? "View A" : "View B";
        int count = active.Selections.Length;
        OccurrenceButton.Classes.Set("current", count > 1);
        PositionLabel.Text = count > 1 ? $"{count:N0} cursors" : $"Ln {caret.Line + 1:N0}, Col {caret.Column + 1:N0}";
        UndoButton.IsEnabled = doc.CanUndo;
        RedoButton.IsEnabled = doc.CanRedo;
        ResetButton.IsEnabled = !doc.IsReadOnly && doc.IsModified;
        HistoryLabel.Text = IsPinned ? "View B  ·  Read only"
            : PaneB.IsVisible ? "Shared document  ·  2 views" : "Single view";
        LinesCount.Text = $"{doc.LineCount:N0}";
        UnitsCount.Text = $"{doc.Length:N0}";
        Revision.Text = doc.Version.ToString();
        WrapButton.Classes.Set("current", active.WrapLines);
        NumbersButton.Classes.Set("current", active.ShowLineNumbers);
        RefreshIssues();
        RefreshFindBar();
    }

    private void RefreshIssues()
    {
        var child = active.Analysis?.LanguageAt(active.Document!.Snapshot.GetOffset(active.Caret));
        Language.Text = child is null ? current.Language : $"{current.Language} / {child.ToUpperInvariant()}";
        CompleteButton.IsVisible = active.Language?.Completion is not null;
        CompleteButton.IsEnabled = !active.IsReadOnly && active.Selections.Length == 1;
        FixButton.IsVisible = !active.QuickFixesAtCaret.IsEmpty;
        IssuesButton.IsVisible = active.Language?.Analyzer is not null && active.Analysis?.HasDiagnosticReport != false;
        InlineButton.IsVisible = IssuesButton.IsVisible;
        InlineButton.Classes.Set("current", active.ShowInlineDiagnostics);
        if (!IssuesButton.IsVisible) return;
        var count = active.Analysis?.Diagnostics.Length;
        IssuesButton.IsEnabled = count > 0;
        var (icon, color) = active.HighestDiagnosticSeverity switch
        {
            DiagnosticSeverity.Error => ("\uE088", "Problem"),
            DiagnosticSeverity.Warning => ("\uE07B", "Amber"),
            DiagnosticSeverity.Information => ("\uE0FE", "Blue"),
            _ => count is null ? ("", "Muted") : ("\uE225", "Mint")
        };
        IssueIcon.Text = icon;
        IssueLabel.Text = count switch { null => "Checking...", 0 => "No issues", 1 => "1 issue", _ => $"{count} issues" };
        if (this.TryFindResource(color, ActualThemeVariant, out var brush))
            IssueIcon.Foreground = IssueLabel.Foreground = (IBrush?)brush;
        ToolTip.SetTip(IssuesButton, count > 0 ? "Go to next issue" : null);
        AutomationProperties.SetName(IssuesButton, count > 0 ? "Go to next issue" : IssueLabel.Text);
    }

    private void NextIssue()
    {
        active.Focus();
        active.GoToNextDiagnostic();
    }

    private void UpdateMetrics()
    {
        CachedRows.Text = active.CachedLines.ToString();
        DrawTime.Text = $"{active.LastDrawMilliseconds:F2} ms";
        HeapSize.Text = $"{GC.GetTotalMemory(false) / 1048576d:F1} MiB";
    }
}
