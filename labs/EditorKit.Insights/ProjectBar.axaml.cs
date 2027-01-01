using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Workspace;

namespace EditorKit.Insights;

public sealed record ProjectSession(object Scope, string Key, string Name, string Coverage,
    Func<ProjectAction, TextPoint, CancellationToken, Task<ProjectHit[]>> Read,
    Func<string, TextSnapshot?, Task<bool>> Open,
    Func<(int Uses, int UsedBy)?>? Counts = null,
    Func<RenamePreview, bool>? IsCurrent = null)
{
    public string LanguageId { get; init; } = "";
    /// <summary>Optional host handling for revision-checked hits without an in-memory document.</summary>
    public Func<ProjectHit, Task<bool>>? Reveal { get; init; }
    public Func<IEnumerable<ProjectFile>>? Files { get; init; }
    public Func<bool>? CanEdit { get; init; }
    public Func<RenamePreview, bool>? ApplyRename { get; init; }
}

/// <summary>Optional view over a host-authorized project. The host owns reads and navigation.</summary>
public sealed partial class ProjectBar : UserControl
{
    private readonly Parts ui;
    private sealed class Parts(ProjectBar owner)
    {
        public Button Back { get; } = owner.Required<Button>(nameof(Back));
        public Button Forward { get; } = owner.Required<Button>(nameof(Forward));
        public Button Search { get; } = owner.Required<Button>(nameof(Search));
        public Button Structure { get; } = owner.Required<Button>(nameof(Structure));
        public Button Docs { get; } = owner.Required<Button>(nameof(Docs));
        public Button Problems { get; } = owner.Required<Button>(nameof(Problems));
        public StackPanel Crumbs { get; } = owner.Required<StackPanel>(nameof(Crumbs));
        public TextBlock ProblemCount { get; } = owner.Required<TextBlock>(nameof(ProblemCount));
        public global::Avalonia.Controls.Shapes.Path ProblemIcon { get; } =
            owner.Required<global::Avalonia.Controls.Shapes.Path>(nameof(ProblemIcon));
        public ScrollViewer Documentation { get; } = owner.Required<ScrollViewer>(nameof(Documentation));
        public TextBlock Signature { get; } = owner.Required<TextBlock>(nameof(Signature));
        public SelectableTextBlock Description { get; } = owner.Required<SelectableTextBlock>(nameof(Description));
        public Button Uses { get; } = owner.Required<Button>(nameof(Uses));
        public Button UsedBy { get; } = owner.Required<Button>(nameof(UsedBy));
        public Button Refs { get; } = owner.Required<Button>(nameof(Refs));
        public Button Peek { get; } = owner.Required<Button>(nameof(Peek));
        public Button Hints { get; } = owner.Required<Button>(nameof(Hints));
        public Button Rename { get; } = owner.Required<Button>(nameof(Rename));
        public Button Actions { get; } = owner.Required<Button>(nameof(Actions));
        public Button ApplyEdit { get; } = owner.Required<Button>(nameof(ApplyEdit));
        public Button Close { get; } = owner.Required<Button>(nameof(Close));
        public Button Go { get; } = owner.Required<Button>(nameof(Go));
        public TextBlock ScopeLabel { get; } = owner.Required<TextBlock>(nameof(ScopeLabel));
        public TextBlock Status { get; } = owner.Required<TextBlock>(nameof(Status));
        public TextBlock Heading { get; } = owner.Required<TextBlock>(nameof(Heading));
        public Border PanelBox { get; } = owner.Required<Border>(nameof(PanelBox));
        public StackPanel Lines { get; } = owner.Required<StackPanel>(nameof(Lines));
        public TextBox Filter { get; } = owner.Required<TextBox>(nameof(Filter));
        public ListBox Hits { get; } = owner.Required<ListBox>(nameof(Hits));
        public Grid Results { get; } = owner.Required<Grid>(nameof(Results));
    }

    private T Required<T>(string name) where T : Control =>
        this.FindControl<T>(name) ?? throw new InvalidOperationException($"Missing {name} in ProjectBar.");

    private readonly ProjectHistory history = new();
    private CodeEditor? editor;
    private ProjectSession? session;
    private TypeHints? hints;
    private bool showHints = true;
    private bool opening;
    private CancellationTokenSource? request;
    private ProjectHit[] results = [];
    private TextSnapshot? origin;
    private ProjectAction currentAction;
    private RenamePreview? proposal;
    private bool renaming;
    private TextPoint renamePoint;
    private static readonly IBrush ActiveText = Brush.Parse("#95E7D1");
    private static readonly IBrush NormalText = Brush.Parse("#C1D6E5");
    private static readonly FontFamily Mono = new(OperatingSystem.IsMacOS() ? "Menlo" : "Consolas, DejaVu Sans Mono, monospace");

    public bool IsOpen => ui.PanelBox.IsVisible;
    public int HintCount => hints?.Count ?? 0;
    public int ResultCount => results.Length;
    public ProjectHit? Selected => ui.Hits.SelectedItem as ProjectHit;

    /// <summary>Include a successful external jump (e.g. host F12) in this scope's history.</summary>
    public void Remember(object scope, ProjectPosition from)
    {
        if (opening || !ReferenceEquals(session?.Scope, scope) || session?.Key == from.Key) return;
        history.Record(from);
        Refresh();
    }

    public ProjectBar()
    {
        global::Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(this);
        ui = new(this);
        ui.Back.Click += async (_, _) => await MoveAsync(true);
        ui.Forward.Click += async (_, _) => await MoveAsync(false);
        ui.Search.Click += async (_, _) => await ShowAsync(ProjectAction.Search);
        ui.Structure.Click += async (_, _) => await ShowAsync(ProjectAction.Structure);
        ui.Crumbs.SizeChanged += (_, _) => UpdateTrail();
        ui.Docs.Click += async (_, _) => await ShowAsync(ProjectAction.Documentation);
        ui.Problems.Click += async (_, _) => await ShowAsync(ProjectAction.Problems);
        ui.Signature.FontFamily = Mono;
        ui.Uses.Click += async (_, _) => await ShowAsync(ProjectAction.Uses);
        ui.UsedBy.Click += async (_, _) => await ShowAsync(ProjectAction.UsedBy);
        ui.Peek.Click += async (_, _) => await ShowAsync(ProjectAction.Peek);
        ui.Refs.Click += async (_, _) => await ShowAsync(ProjectAction.References);
        ui.Hints.Click += (_, _) => SetHints(!showHints);
        ui.Rename.Click += (_, _) => StartRename();
        ui.Actions.Click += async (_, _) => await ShowActionsAsync();
        ui.ApplyEdit.Click += (_, _) => ApplyReviewed();
        ui.Filter.TextChanged += (_, _) =>
        {
            if (!IsOpen) return;
            if (renaming) _ = UpdateRenameAsync();
            else if (results.Length > 0) ApplyFilter();
        };
        ui.Hits.SelectionChanged += (_, _) => Preview();
        ui.Hits.DoubleTapped += async (_, _) => await OpenAsync();
        ui.Go.Click += async (_, _) => await OpenAsync();
        ui.Close.Click += (_, _) => Dismiss(true);
        SizeChanged += (_, _) => SizeBar();
        DetachedFromVisualTree += (_, _) => Connect(null, null);
    }

    public void SetHints(bool value)
    {
        showHints = value;
        if (hints != null) hints.Enabled = value;
        ui.Hints.Classes.Set("active", value);
    }

    private void SizeBar()
    {
        ui.ScopeLabel.IsVisible = Bounds.Width >= 685;
        ui.Refs.IsVisible = Bounds.Width >= 365 && editor?.Language?.Navigation != null;
        ui.Rename.IsVisible = Bounds.Width >= 370 && CanRename;
        ui.Actions.IsVisible = Bounds.Width >= 325 && CanModify &&
            (editor?.Language?.CodeActions != null || editor?.Analysis?.Diagnostics.Any(d => d.Fix != null || !d.Alternatives.IsDefaultOrEmpty) == true);
        ui.Uses.IsVisible = ui.UsedBy.IsVisible = Bounds.Width >= 500 && session?.Coverage.Length > 0;
        ui.Back.IsVisible = ui.Forward.IsVisible = Bounds.Width >= 295;
        ui.Crumbs.IsVisible = Bounds.Width >= 250;
        UpdateTrail();
        ui.Results.ColumnDefinitions[0].Width = new GridLength(Bounds.Width < 480 ? 48 : 38, GridUnitType.Star);
    }

    public void Connect(CodeEditor? view, ProjectSession? next)
    {
        Dismiss();
        if (!ReferenceEquals(session?.Scope, next?.Scope))
        {
            history.Clear();
            diagnostics = new();
        }
        if (editor != view)
        {
            if (editor != null)
            {
                editor.AnalysisChanged -= AnalysisChanged;
                editor.SelectionChanged -= CaretChanged;
                editor.GotFocus -= ReturnToSource;
            }
            hints?.Dispose();
            editor = view;
            hints = view == null ? null : new TypeHints(view) { Enabled = showHints };
            if (view != null)
            {
                view.AnalysisChanged += AnalysisChanged;
                view.SelectionChanged += CaretChanged;
                view.GotFocus += ReturnToSource;
            }
        }
        session = next;
        IsVisible = view != null && next != null;
        ui.ScopeLabel.Text = next?.Coverage;
        ToolTip.SetTip(ui.Uses, "Dependencies: " + next?.Coverage);
        ToolTip.SetTip(ui.UsedBy, "Impact: " + next?.Coverage);
        AnalyzeView();
        Refresh();
    }

    private void ReturnToSource(object? sender, EventArgs args)
    {
        if (IsOpen) Dismiss();
    }

    private void AnalysisChanged(object? sender, EventArgs args)
    {
        if (IsOpen && (origin != editor?.Document?.Snapshot || editor?.Analysis == null)) Dismiss();
        AnalyzeView();
        Refresh();
    }

    public void Refresh()
    {
        ui.Back.IsEnabled = !opening && history.Back != null;
        ui.Forward.IsEnabled = !opening && history.Forward != null;
        ui.Hints.IsVisible = hints?.Supported == true;
        ui.Hints.Classes.Set("active", showHints);
        var counts = session?.Counts?.Invoke();
        ui.Uses.Content = counts == null ? "Uses" : $"Uses  {counts.Value.Uses}";
        ui.UsedBy.Content = counts == null ? "Used by" : $"Used by  {counts.Value.UsedBy}";
        SizeBar();
    }

    public void Dismiss(bool focus = false)
    {
        request?.Cancel();
        request = null;
        ui.PanelBox.IsVisible = false;
        ui.Documentation.IsVisible = false;
        ui.Results.IsVisible = true;
        ui.Signature.Text = ui.Description.Text = null;
        ui.Go.IsVisible = true;
        ui.ApplyEdit.IsVisible = ui.ApplyEdit.IsEnabled = false;
        actions = null;
        editLanguage = null;
        suggestedName = null;
        results = [];
        proposal = null;
        renaming = false;
        origin = null;
        ui.Hits.ItemsSource = null;
        ui.Lines.Children.Clear();
        ui.Filter.Text = "";
        ui.Status.Text = "";
        if (focus) editor?.Focus();
    }

    public async Task ShowAsync(ProjectAction action)
    {
        if (opening || session is not { } context || editor?.Document?.Snapshot is not { } text) return;
        Dismiss();
        var caret = editor.Anchor.CompareTo(editor.Caret) < 0 ? editor.Anchor : editor.Caret;
        var language = editor.Language;
        using var owner = new CancellationTokenSource();
        request = owner;
        origin = text;
        currentAction = action;
        ui.Filter.IsVisible = true;
        ui.Heading.IsVisible = false;
        ui.PanelBox.Height = 198;
        ui.Filter.PlaceholderText = action switch
        {
            ProjectAction.Search => "Find in project",
            ProjectAction.Peek => "Definition",
            ProjectAction.References => "Symbol references",
            ProjectAction.Structure => "Document structure",
            ProjectAction.Problems => "Problems",
            ProjectAction.Documentation => "Documentation",
            ProjectAction.Uses => "Dependencies",
            _ => "Used by"
        };
        ui.Status.Text = "Searching...";
        ui.Go.IsEnabled = false;
        ui.PanelBox.IsVisible = true;
        ui.Filter.Focus();
        try
        {
            if (action == ProjectAction.Documentation)
            {
                await ExplainAsync(context, text, language, caret, owner);
                return;
            }
            ProjectHit[] found;
            if (action == ProjectAction.Structure)
                found = (await structure.WaitAsync(owner.Token))?.Entries(context.Key) ?? [];
            else if (action == ProjectAction.Problems)
                found = CollectProblems();
            else if (action == ProjectAction.Search)
            {
                found = await context.Read(action, caret, owner.Token);
                if (language?.Analyzer is TypeScriptBody && await structure.WaitAsync(owner.Token) is { } local)
                    found = [.. local.Entries(context.Key), .. found];
            }
            else
            {
                found = await ProjectSearch.SymbolsAsync(action, context.Key, context.Name, language, text, caret, owner.Token);
                if (found.Length == 0 && action != ProjectAction.References)
                    found = await context.Read(action, caret, owner.Token);
            }
            if (request != owner || session != context || origin != text) return;
            results = found;
            if (action == ProjectAction.Peek && found.Length == 1)
            {
                ui.Filter.IsVisible = false;
                ui.Heading.IsVisible = true;
                ui.Heading.Text = "Definition";
                ui.PanelBox.Height = 49 + 18 * Math.Clamp(found[0].Text?.LineCount ?? 3, 3, 8);
                ui.Go.Focus();
            }
            ApplyFilter();
            Refresh();
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception) { if (request == owner) ui.Status.Text = "Unavailable"; }
        finally { if (request == owner) request = null; }
    }

    private void ApplyFilter()
    {
        var filtered = renaming ? results : ProjectSearch.Filter(results, ui.Filter.Text ?? "", 81);
        bool more = !renaming && filtered.Length > 80;
        ui.Hits.ItemsSource = more ? filtered[..80] : filtered;
        ui.Hits.SelectedIndex = filtered.Length == 0 ? -1 : 0;
        if (!renaming && actions == null && currentAction == ProjectAction.Structure && string.IsNullOrEmpty(ui.Filter.Text) &&
            map != null && editor?.Document?.Snapshot == map.Snapshot &&
            map.PathAt(map.Snapshot.GetOffset(editor.Caret)).LastOrDefault() is { } scope)
        {
            int selected = Array.FindIndex(filtered, h => h.Span == scope.Selection && h.Name == scope.Name);
            if (selected >= 0 && selected < ui.Hits.ItemCount)
            {
                ui.Hits.SelectedIndex = selected;
                ui.Hits.ScrollIntoView(selected);
            }
        }
        ui.Status.Text = more ? "80+" : filtered.Length == 0 ? "No matches" : filtered.Length.ToString();
        if (currentAction == ProjectAction.Peek && !ui.Filter.IsVisible) ui.Status.Text = "";
        if (!renaming && currentAction is ProjectAction.Uses or ProjectAction.UsedBy && string.IsNullOrEmpty(ui.Filter.Text) &&
            session?.Counts?.Invoke() is { } counts && !more)
        {
            int direct = currentAction == ProjectAction.Uses ? counts.Uses : counts.UsedBy;
            if (filtered.Length > direct) ui.Status.Text = $"{direct} direct + {filtered.Length - direct} indirect";
        }
        Preview();
    }

    private void Preview()
    {
        ui.Lines.Children.Clear();
        var hit = Selected;
        ui.Go.IsEnabled = hit != null;
        ui.ApplyEdit.IsEnabled = false;
        if (hit == null) return;
        if (actions?.TryGetValue(hit, out var fix) == true)
        {
            foreach (var edit in fix.Edits) PreviewEdit(fix.Snapshot, edit);
            ui.ApplyEdit.IsEnabled = CanModify;
            return;
        }
        if (renaming && proposal != null && hit.Text is { } source && hit.Span is { } location)
        {
            var edit = proposal.Documents.First(doc => doc.Snapshot == source).Edits
                .First(e => source.GetOffset(e.Start) == location.Start);
            PreviewEdit(source, edit);
            ui.ApplyEdit.IsEnabled = CanModify && ValidRename();
            return;
        }
        if (hit.Severity is { } severity)
        {
            ui.Lines.Children.Add(new TextBlock { Text = severity + "   /   " + hit.Name, FontSize = 11,
                Foreground = NormalText, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 3) });
            ui.Lines.Children.Add(new TextBlock
            {
                Text = hit.Detail, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6),
                Foreground = severity == DiagnosticSeverity.Error ? ProblemRed : ProblemAmber
            });
        }
        if (hit.Text is not { } text)
        {
            ui.Lines.Children.Add(new TextBlock { Text = hit.Name, Foreground = ActiveText, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
            ui.Lines.Children.Add(new TextBlock { Text = hit.Detail, Foreground = NormalText, FontSize = 11, TextWrapping = TextWrapping.Wrap });
            if (hit.Excerpt is { } excerpt)
                ui.Lines.Children.Add(new TextBlock { Text = excerpt, Foreground = ActiveText, FontSize = 12,
                    Margin = new(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap });
            return;
        }
        if (hit.Severity != null && hit.Span == null) return;
        var point = hit.Span is { } span && span.Fits(text.Length) ? text.GetPoint(span.Start) : default;
        int first = Math.Max(0, point.Line - 2);
        int left = Math.Max(0, point.Column - 24);
        for (int line = first; line < Math.Min(first + 8, text.LineCount); line++)
        {
            int length = text.GetLineLength(line);
            string slice = length <= left ? "" : text.GetLineSlice(line, left, Math.Min(180, length - left));
            ui.Lines.Children.Add(new TextBlock
            {
                Text = $"{line + 1,3}  {slice}", FontFamily = Mono, FontSize = 11.5, LineHeight = 17,
                Foreground = line == point.Line ? ActiveText : NormalText, TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
    }

    public Task OpenAsync() => actions == null && Selected is { } hit && (!renaming || ValidRename())
        ? NavigateAsync(hit.Key, hit.Text, hit.Span, null, null, hit) : Task.CompletedTask;

    public Task MoveAsync(bool reverse) => (reverse ? history.Back : history.Forward) is { } target
        ? NavigateAsync(target.Key, null, null, target.Caret, reverse) : Task.CompletedTask;

    private async Task NavigateAsync(string key, TextSnapshot? expected, TextSpan? span, TextPoint? position, bool? reverse,
        ProjectHit? hit = null)
    {
        if (opening || session is not { } context || editor?.Document == null) return;
        var from = new ProjectPosition(context.Key, editor.Caret);
        opening = true;
        Dismiss();
        try
        {
            bool opened = hit != null && context.Reveal != null
                ? await context.Reveal(hit) : await context.Open(key, expected);
            if (!opened) return;
            // Host tabs restore their own saved selection at Loaded priority.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(session?.Scope, context.Scope) || session?.Key != key ||
                    editor?.Document is not { } doc || expected != null && expected != doc.Snapshot) return;
                if (position is { } caret) editor.Select(doc.Clamp(caret), doc.Clamp(caret));
                else if (span is { } range && range.Fits(doc.Snapshot.Length))
                    editor.Select(doc.Snapshot.GetPoint(range.Start), doc.Snapshot.GetPoint(range.End));
                if (reverse is { } backwards) history.Move(backwards, from);
                else if (from != new ProjectPosition(key, editor.Caret)) history.Record(from);
                editor.Focus();
            }, DispatcherPriority.Loaded);
        }
        finally { opening = false; Refresh(); }
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (e.Handled || opening || !IsEffectivelyVisible || !IsEffectivelyEnabled || session == null ||
            editor?.IsComposing == true) return false;
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (!IsKeyboardFocusWithin && editor?.IsKeyboardFocusWithin != true) return false;
        if (IsOpen && e.Key == Key.Escape) Dismiss(true);
        else if (IsOpen && e.Key == Key.Enter && ui.ApplyEdit.IsVisible &&
            (ui.ApplyEdit.IsFocused || e.KeyModifiers == command))
        {
            if (ui.ApplyEdit.IsEnabled) ApplyReviewed();
        }
        else if (IsOpen && e.Key == Key.Enter && !ui.Close.IsFocused) _ = OpenAsync();
        else if (IsOpen && e.Key is Key.Down or Key.Up && ui.Hits.ItemCount > 0)
        {
            ui.Hits.SelectedIndex = Math.Clamp(ui.Hits.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, ui.Hits.ItemCount - 1);
            ui.Hits.ScrollIntoView(ui.Hits.SelectedIndex);
        }
        else if (e.Key == Key.T && e.KeyModifiers == command) _ = ShowAsync(ProjectAction.Search);
        else if (e.Key == Key.O && e.KeyModifiers == (command | KeyModifiers.Shift)) _ = ShowAsync(ProjectAction.Structure);
        else if (e.Key == Key.M && e.KeyModifiers == (command | KeyModifiers.Shift)) _ = ShowAsync(ProjectAction.Problems);
        else if (editor?.IsKeyboardFocusWithin != true) return false;
        else if (e.Key == Key.F1 && e.KeyModifiers == KeyModifiers.None) _ = ShowAsync(ProjectAction.Documentation);
        else if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None && CanRename) StartRename();
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Alt && CanModify) _ = ShowActionsAsync();
        else if (e.Key == Key.F12 && e.KeyModifiers == KeyModifiers.Alt) _ = ShowAsync(ProjectAction.Peek);
        else if (e.Key == Key.F12 && e.KeyModifiers == KeyModifiers.Shift) _ = ShowAsync(ProjectAction.References);
        else if (OperatingSystem.IsMacOS() && e.Key is Key.OemOpenBrackets or Key.OemCloseBrackets && e.KeyModifiers == command)
            _ = MoveAsync(e.Key == Key.OemOpenBrackets);
        else if (!OperatingSystem.IsMacOS() && e.Key is Key.Left or Key.Right && e.KeyModifiers == KeyModifiers.Alt)
            _ = MoveAsync(e.Key == Key.Left);
        else return false;
        return e.Handled = true;
    }
}
