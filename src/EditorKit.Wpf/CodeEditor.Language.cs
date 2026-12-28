using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using EditorKit.Core;

namespace EditorKit.Wpf;

public sealed partial class CodeEditor
{
    private readonly LanguageWorker<ImmutableArray<CompletionItem>> completionWorker = new();
    private readonly LanguageWorker<SignatureHelp?> signatureWorker = new();
    private readonly LanguageWorker<SymbolTargets?> navigationWorker = new();
    private readonly Border popup = new()
    {
        Visibility = Visibility.Collapsed, Padding = new Thickness(5), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5), Cursor = Cursors.Arrow, ClipToBounds = true
    };
    private DiagnosticIndex? diagnostics => analysisState.Issues;
    private int focusedIssue = -1;
    private CompletionRequest? completion;
    private ImmutableArray<CompletionItem> suggestions = [];
    private int selected;
    private QuickFix? fix;

    /// <summary>Most recent result for the current language and revision, null while unavailable.</summary>
    public LanguageAnalysis? Analysis => analysisState.Current;
    /// <summary>Raised on the UI thread after publication or invalidation.</summary>
    public event EventHandler? AnalysisChanged;
    /// <summary>Provider failure on the UI thread. Do not log source text or raw exceptions.</summary>
    public event Action<Exception>? LanguageFailed;
    /// <summary>Host-owned navigation to an already known, versioned document.</summary>
    public event Action<DocumentLocation>? NavigationRequested;
    /// <summary>Whether a completion is available for acceptance.</summary>
    public bool IsCompletionOpen => !suggestions.IsDefaultOrEmpty;
    /// <summary>Whether the current proposal is a quick fix.</summary>
    public bool IsQuickFixOpen => fix is not null;
    /// <summary>Whether a call signature is visible.</summary>
    public bool IsSignatureHelpOpen { get; private set; }
    /// <summary>The highest severity for this revision, when available.</summary>
    public DiagnosticSeverity? HighestDiagnosticSeverity => diagnostics?.HighestSeverity;
    /// <summary>The selected diagnostic or first issue covering the caret.</summary>
    public Diagnostic? DiagnosticAtCaret => diagnostics is null ? null : focusedIssue >= 0
        ? diagnostics.Items[focusedIssue] : diagnostics.At(diagnostics.Snapshot.GetOffset(Caret));

    private void ReportFailure(Exception error) => LanguageFailed?.Invoke(error);

    private void AnalysisUpdated(bool syntaxChanged)
    {
        focusedIssue = -1;
        if (syntaxChanged && Analysis is { } result)
        {
            visual.SetFolds(result.Folds.AsSpan());
            UpdateViewport(RenderSize);
            layouts?.Discard();
        }
        else if (IsQuickFixOpen) ClosePopup();
        InvalidateVisual();
        AnalysisChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Move between diagnostics with wraparound, without applying a correction.</summary>
    public bool GoToNextDiagnostic(bool backwards = false)
    {
        if (IsComposing || diagnostics is not { } index || session is null) return false;
        int i = index.Navigate(index.Snapshot.GetOffset(Caret), backwards, focusedIssue);
        if (i < 0) return false;
        session.MoveTo(index.Snapshot.GetPoint(index.Items[i].Span.Start));
        Reveal(issue: i);
        if (diagnostics == index && !ShowQuickFix()) ShowHover();
        return true;
    }

    /// <summary>Ask for suggestions for a single empty selection. Results are never inserted automatically.</summary>
    public void ShowCompletions()
    {
        ClosePopup();
        if (IsComposing || session is not { Selections.Length: 1, HasSelection: false } view ||
            IsReadOnly || LanguageServices?.Completion is not { } provider) return;
        var snapshot = view.Document.Snapshot;
        var request = new CompletionRequest(snapshot, snapshot.GetOffset(Caret));
        completion = request;
        completionWorker.Submit(token => provider.CompleteAsync(request, token), items =>
        {
            if (!ReferenceEquals(request, completion) || session != view || snapshot != view.Document.Snapshot ||
                view.Selections.Length != 1 || view.HasSelection || snapshot.GetOffset(Caret) != request.Offset ||
                LanguageServices?.Completion != provider || items.IsDefaultOrEmpty) return;
            suggestions = items;
            selected = 0;
            DrawSuggestions();
        }, ReportFailure);
    }

    /// <summary>Show the current version-bound correction for explicit acceptance.</summary>
    public bool ShowQuickFix()
    {
        ClosePopup();
        if (IsComposing || IsReadOnly || Selections.Length != 1 || DiagnosticAtCaret is not { Fix: { } proposal } problem ||
            proposal.Snapshot != Document?.Snapshot) return false;
        fix = proposal;
        var details = Caption(proposal.Title, Colors.Accent);
        details.Cursor = Cursors.Hand;
        details.MouseLeftButtonDown += (_, e) => { e.Handled = true; Accept(); };
        Present(new StackPanel { Children = { Caption(problem.Message, Colors.Ink), details } });
        return true;
    }

    /// <summary>Display the current issue or the provider's plain text documentation.</summary>
    public bool ShowHover()
    {
        ClosePopup();
        if (IsComposing || session is null) return false;
        string? message = DiagnosticAtCaret?.Message ?? Analysis?.HoverAt(session.Document.Snapshot.GetOffset(Caret));
        if (string.IsNullOrEmpty(message)) return false;
        Present(Caption(message, Colors.Ink));
        return true;
    }

    /// <summary>Display signature help at the current argument.</summary>
    public void ShowSignatureHelp()
    {
        ClosePopup();
        if (IsComposing || session is not { Selections.Length: 1 } view || LanguageServices?.Signatures is not { } provider) return;
        var basis = view.Document.Snapshot;
        var ranges = view.Selections;
        int position = basis.GetOffset(Caret);
        signatureWorker.Submit(token => provider.GetSignatureAsync(basis, position, token), help =>
        {
            if (help is null || session != view || basis != view.Document.Snapshot || ranges != view.Selections ||
                LanguageServices?.Signatures != provider) return;
            var label = Caption(help.Label, Colors.Ink);
            if (help.ActiveParameter is { } part && part.Fits(help.Label.Length))
            {
                label.Inlines.Clear();
                label.Inlines.Add(help.Label[..part.Start]);
                label.Inlines.Add(new Run(help.Label[part.Start..part.End]) { Foreground = Colors.Accent, FontWeight = FontWeights.Bold });
                label.Inlines.Add(help.Label[part.End..]);
            }
            IsSignatureHelpOpen = true;
            Present(label);
        }, ReportFailure);
    }

    /// <summary>Go to the definition or next use. Only the host may open another document.</summary>
    public void NavigateSymbol(bool nextReference = false)
    {
        ClosePopup();
        if (IsComposing || session is not { Selections.Length: 1 } view || LanguageServices?.Navigation is not { } provider) return;
        var basis = view.Document.Snapshot;
        var ranges = view.Selections;
        int offset = basis.GetOffset(view.Start);
        var query = nextReference ? SymbolQuery.References : SymbolQuery.Definition;
        navigationWorker.Submit(token => provider.GetTargetsAsync(basis, offset, query, token), targets =>
        {
            if (session != view || basis != view.Document.Snapshot || ranges != view.Selections ||
                LanguageServices?.Navigation != provider) return;
            if (!SymbolNavigation.TryNavigate(targets, basis, offset, nextReference, Select, NavigationRequested))
                Present(Caption(nextReference ? "No references in this document." : "No local definition.", Colors.Ink));
        }, ReportFailure);
    }

    private TextBlock Caption(string label, Brush color) => new()
    {
        Text = label, Foreground = color, FontSize = Math.Clamp(FontSize * .9, 12, 18),
        TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Padding = new Thickness(8, 4, 8, 4)
    };

    private void DrawSuggestions()
    {
        var list = new StackPanel { MinWidth = 180 };
        int first = Math.Clamp(selected - 3, 0, Math.Max(0, suggestions.Length - 7));
        for (int i = first; i < Math.Min(first + 7, suggestions.Length); i++)
        {
            int item = i;
            var label = Caption(suggestions[i].Label, Colors.Ink);
            label.TextWrapping = TextWrapping.NoWrap;
            label.Background = i == selected ? Colors.Selection : Brushes.Transparent;
            label.Cursor = Cursors.Hand;
            label.MouseLeftButtonDown += (_, e) => { selected = item; e.Handled = true; Accept(); };
            list.Children.Add(label);
        }
        var detail = suggestions[selected].Detail;
        if (!string.IsNullOrEmpty(detail)) list.Children.Add(Caption(detail, Colors.Muted));
        Present(list);
    }

    private void Present(UIElement content)
    {
        popup.Background = Colors.Active;
        popup.BorderBrush = Colors.Muted;
        popup.Child = content;
        popup.Visibility = Visibility.Visible;
        InvalidateMeasure();
    }

    private void ArrangePopup()
    {
        var anchor = CaretRect;
        double w = Math.Min(width, popup.DesiredSize.Width), h = Math.Min(height, popup.DesiredSize.Height);
        double x = Math.Clamp(anchor.Left, 0, width - w);
        double y = anchor.Bottom + 4 + h <= height ? anchor.Bottom + 4 : Math.Max(0, anchor.Top - h - 4);
        popup.Arrange(new Rect(x, y, w, h));
    }

    private void ClosePopup()
    {
        completionWorker.Cancel();
        navigationWorker.Cancel();
        signatureWorker.Cancel();
        popup.Visibility = Visibility.Collapsed;
        popup.Child = null;
        suggestions = [];
        completion = null;
        fix = null;
        IsSignatureHelpOpen = false;
    }

    private void Accept()
    {
        if (session is not { } view) return;
        var request = completion;
        var chosen = IsCompletionOpen ? suggestions[selected] : null;
        var action = fix;
        ClosePopup();
        if (chosen is not null) request?.TryApply(view, chosen);
        else if (action is not null && action == DiagnosticAtCaret?.Fix) action.TryApply(view.Document);
        Reveal();
    }

    private bool LanguageKey(Key key, bool control, bool shift)
    {
        if (!control && key == Key.Escape && (popup.IsVisible || completionWorker.IsBusy ||
            signatureWorker.IsBusy || navigationWorker.IsBusy)) ClosePopup();
        else if (!control && (IsCompletionOpen || IsQuickFixOpen) && key is Key.Enter or Key.Tab) Accept();
        else if (!control && IsCompletionOpen && key is Key.Up or Key.Down)
        {
            selected = (selected + suggestions.Length + (key == Key.Down ? 1 : -1)) % suggestions.Length;
            DrawSuggestions();
        }
        else if (control && shift && key == Key.Space && LanguageServices?.Signatures is not null) ShowSignatureHelp();
        else if (control && !shift && key == Key.Space && LanguageServices?.Completion is not null) ShowCompletions();
        else if (control && key == Key.OemPeriod) return ShowQuickFix();
        else if (control && key == Key.M) return ToggleFold(Caret.Line);
        else if (!control && key == Key.F1) return ShowHover();
        else if (!control && key == Key.F8) return GoToNextDiagnostic(shift);
        else if (!control && key == Key.F12 && LanguageServices?.Navigation is not null) NavigateSymbol(shift);
        else return false;
        return true;
    }
}
