using System.Collections.Immutable;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using EditorKit.Core;

namespace EditorKit.Avalonia;

public sealed partial class CodeEditor
{
    /// <summary>Avalonia binding for <see cref="Language"/>.</summary>
    public static readonly StyledProperty<EditorLanguage?> LanguageProperty =
        AvaloniaProperty.Register<CodeEditor, EditorLanguage?>(nameof(Language));

    private readonly LanguageWorker<(LanguageAnalysis Result, DiagnosticIndex? Issues)> analysisWorker = new();
    private readonly LanguageWorker<ImmutableArray<CompletionItem>> completionWorker = new();
    private readonly LanguagePopup popup = new();
    private readonly DispatcherTimer hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private CompletionRequest? completion;
    private Point hoverAt;

    /// <summary>Optional capabilities for this view. Reassign to change context or clear to disconnect.</summary>
    public EditorLanguage? Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    /// <summary>Current results, or null while unavailable or waiting. Null does not imply valid text.</summary>
    public LanguageAnalysis? Analysis { get; private set; }
    /// <summary>Whether the editor is displaying completion candidates.</summary>
    public bool IsCompletionOpen => popup.Selected is not null;
    /// <summary>Whether the editor is displaying token or diagnostic information.</summary>
    public bool IsHoverOpen => popup.IsVisible && !IsCompletionOpen && !IsQuickFixOpen && !IsSignatureHelpOpen;
    /// <summary>Whether a proposed correction is awaiting explicit acceptance.</summary>
    public bool IsQuickFixOpen => popup.Fix is not null;
    /// <summary>The current diagnostic's correction, or null when the view cannot accept it.</summary>
    public QuickFix? QuickFixAtCaret => Selections.Length == 1 && !IsReadOnly && DiagnosticAtCaret?.Fix is { } fix && fix.Snapshot == Document?.Snapshot
        ? fix : null;
    /// <summary>Raised on the UI thread when results arrive or become invalid.</summary>
    public event EventHandler? AnalysisChanged;
    /// <summary>Reports a provider failure on the UI thread. Exceptions may include sensitive text.</summary>
    public event Action<Exception>? LanguageFailed;

    private void InitializeLanguage()
    {
        VisualChildren.Add(popup);
        LogicalChildren.Add(popup);
        popup.Accepted += AcceptCompletion;
        popup.FixAccepted += ApplyQuickFix;
        hoverTimer.Tick += (_, _) =>
        {
            hoverTimer.Stop();
            if (!IsPointerOver || completion is not null || session is null || visual.Count == 0) return;
            if (DiagnosticHit(hoverAt) is { } index)
            {
                popup.ShowInfo(new Rect(hoverAt, new Size(1, 15)), diagnostics!.Items[index].Message);
                InvalidateMeasure();
                return;
            }
            if (hoverAt.X < Gutter) return;
            var position = PointAt(hoverAt);
            var segment = visual[RowAt(hoverAt.Y)];
            if (hoverAt.X > TextLeft + Row(segment).X(segment.End) + layouts.CellWidth) return;
            ShowInfo(position, new Rect(hoverAt, new Size(1, 15)));
        };
    }

    private void AnalyzeDocument(bool editing)
    {
        ClosePopup();
        analysisWorker.Cancel();
        Cursor = textCursor;
        diagnostics = null;
        focusedIssue = -1;
        if (Analysis is not null)
        {
            Analysis = null;
            AnalysisChanged?.Invoke(this, EventArgs.Empty);
        }
        if (!editing)
        {
            visual.ClearFolds();
            RefreshStyles();
        }
        if (session is not { } view || Language?.Analyzer is not { } analyzer) return;
        var basis = view.Document.Snapshot;
        analysisWorker.Submit(async token =>
        {
            var analysis = await analyzer.AnalyzeAsync(basis, token).ConfigureAwait(false);
            return (analysis, Index(analysis, token));
        }, result => Publish(result.Result, result.Issues), error =>
        {
            var failure = new LanguageAnalysis { Diagnostics = [new(default, "Language analysis failed.")] };
            Publish(failure, Index(failure, default));
            LanguageFailed?.Invoke(error);
        }, editing ? 30 : 0);

        DiagnosticIndex? Index(LanguageAnalysis result, CancellationToken token) =>
            result.Diagnostics.IsDefaultOrEmpty ? null : new(basis, result.Diagnostics, token);

        void Publish(LanguageAnalysis result, DiagnosticIndex? index)
        {
            if (session != view || basis != view.Document.Snapshot || Language?.Analyzer != analyzer) return;
            diagnostics = index;
            var items = index?.Items ?? ImmutableArray<Diagnostic>.Empty;
            Analysis = result.Diagnostics == items ? result : result with { Diagnostics = items };
            visual.SetFolds(result.Folds.AsSpan());
            UpdateViewport(Bounds.Size);
            RefreshStyles();
            AnalysisChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Request suggestions for a focused, writable view with an empty selection.</summary>
    public void ShowCompletions()
    {
        ClosePopup();
        if (Language?.Completion is not { } provider || session is not { HasSelection: false, Selections.Length: 1 } view ||
            IsReadOnly || !IsFocused || input.Preedit.Length > 0) return;
        var basis = view.Document.Snapshot;
        var request = new CompletionRequest(basis, basis.GetOffset(view.Caret));
        completion = request;
        completionWorker.Submit(token => provider.CompleteAsync(request, token), items =>
        {
            if (!ReferenceEquals(request, completion) || view != session || view.Document.Snapshot != basis ||
                Language?.Completion != provider || view.Selections.Length != 1 || view.HasSelection || !IsFocused ||
                basis.GetOffset(view.Caret) != request.Offset || items.IsDefaultOrEmpty)
            {
                completion = null;
                return;
            }
            popup.Suggest(CaretRect, items);
            InvalidateMeasure();
        }, error =>
        {
            completion = null;
            LanguageFailed?.Invoke(error);
        });
    }

    private void AcceptCompletion(CompletionItem item)
    {
        var request = completion;
        ClosePopup();
        if (IsFocused && request is not null && session is not null && request.TryApply(session, item)) Reveal();
    }

    /// <summary>Show the current diagnostic and its proposed action. No change until accepted.</summary>
    public bool ShowQuickFix()
    {
        ClosePopup();
        if (!IsFocused || input.Preedit.Length > 0 || QuickFixAtCaret is not { } fix) return false;
        popup.ShowFix(CaretRect, FixHeading(DiagnosticAtCaret!), fix);
        InvalidateMeasure();
        return true;
    }

    private void ApplyQuickFix()
    {
        var fix = popup.Fix;
        ClosePopup();
        if (IsFocused && fix is not null && fix == QuickFixAtCaret && fix.TryApply(Document!)) Reveal();
    }

    private void ClosePopup()
    {
        hoverTimer.Stop();
        completionWorker.Cancel();
        signatureWorker.Cancel();
        navigationWorker.Cancel();
        completion = null;
        if (popup.IsVisible) popup.Close();
    }

    private bool LanguageKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (completion is not null || popup.IsVisible ||
                                   signatureWorker.IsBusy || navigationWorker.IsBusy))
        {
            ClosePopup();
            return true;
        }
        if (e.Key == Key.F8 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
            return GoToNextDiagnostic(backwards: e.KeyModifiers == KeyModifiers.Shift);
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control &&
            !IsReadOnly && Language?.Completion is not null)
        {
            ShowCompletions();
            return true;
        }
        if (e.Key == Key.M && e.KeyModifiers == KeyModifiers.Control) return ToggleFold(Caret.Line);
        if (e.Key == Key.OemPeriod && (e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == Shortcut))
            return ShowQuickFix();
        if (e.KeyModifiers != KeyModifiers.None) return false;
        if (IsQuickFixOpen && e.Key == Key.Enter)
        {
            ApplyQuickFix();
            return true;
        }
        if (e.Key == Key.F1 && Analysis is not null) return ShowHover();
        if (popup.Selected is not { } selected) return false;
        switch (e.Key)
        {
            case Key.Up: popup.Move(-1); return true;
            case Key.Down: popup.Move(1); return true;
            case Key.Enter or Key.Tab: AcceptCompletion(selected); return true;
            default: return false;
        }
    }

    private void QueueHover(Point point)
    {
        Cursor = DiagnosticHit(point).HasValue ? actionCursor : textCursor;
        if (completion is not null || IsQuickFixOpen || Analysis is null || IsSignatureHelpOpen ||
            signatureWorker.IsBusy || navigationWorker.IsBusy) return;
        ClosePopup();
        if (point.X < Gutter && point.X >= MarkerWidth || point.X >= viewportWidth || point.Y < PaddingTop || point.Y >= viewportHeight ||
            point.Y >= Y(visual.Count) || input.Preedit.Length > 0) return;
        hoverAt = point;
        hoverTimer.Start();
    }

    /// <summary>Show documentation or a diagnostic at the caret if available.</summary>
    public bool ShowHover()
    {
        ClosePopup();
        return ShowInfo(Caret, CaretRect);
    }

    private bool ShowInfo(TextPoint point, Rect anchor)
    {
        if (session is null || Analysis is null) return false;
        var hint = point == Caret && DiagnosticAtCaret is { } issue ? issue.Message
            : Analysis.HoverAt(session.Document.Snapshot.GetOffset(point));
        if (string.IsNullOrEmpty(hint)) return false;
        popup.ShowInfo(anchor, hint);
        InvalidateMeasure();
        return true;
    }

    /// <inheritdoc/>
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Cursor = textCursor;
        if (IsHoverOpen) ClosePopup();
    }

    private void ArrangePopup()
    {
        if (!popup.IsVisible) return;
        var anchor = popup.Anchor;
        double width = Math.Min(328, Math.Max(0, viewportWidth - 8));
        double height = popup.DesiredSize.Height;
        double bottom = viewportHeight - anchor.Bottom - 6;
        bool above = bottom < height && anchor.Top > bottom;
        height = Math.Min(height, Math.Max(0, above ? anchor.Top - 5 : bottom));
        double x = Math.Clamp(anchor.Left - 8, 4, Math.Max(4, viewportWidth - width - 4));
        double y = above ? anchor.Top - height - 4 : anchor.Bottom + 4;
        popup.Arrange(new Rect(x, y, width, height));
    }

    private static readonly IBrush[] DarkTokens = BrushesFor("#8BC8FF", "#F5BE82", "#FFA096", "#CDA7FF",
        "#81979C", "#68DCC2", "#8BC8FF", "#F4C5EA", "#DCE2ED");
    private static readonly IBrush[] LightTokens = BrushesFor("#1F589C", "#9C4B00", "#AD3351", "#813FB7",
        "#60767B", "#006B5E", "#1F589C", "#87345A", "#282D3A");
    private static IBrush[] BrushesFor(params string[] colors) => Array.ConvertAll(colors, Brush.Parse);

    private IEnumerable<Highlight> Highlights(int line, int start, int end)
    {
        var analysis = Analysis!;
        var palette = ActualThemeVariant == ThemeVariant.Light ? LightTokens : DarkTokens;
        int origin = session!.Document.Snapshot.GetOffset(new(line, 0));
        for (int i = analysis.FirstTokenAt(origin + start); i < analysis.Tokens.Length; i++)
        {
            var token = analysis.Tokens[i];
            if (token.Span.Start >= origin + end) break;
            if ((uint)token.Kind >= palette.Length) continue;
            int left = Math.Max(start, token.Span.Start - origin);
            int right = Math.Min(end, token.Span.End - origin);
            if (right > left) yield return new(left, right - left, palette[(int)token.Kind]);
        }
    }
}
