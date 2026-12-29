using System.Collections.Immutable;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using EditorKit.Core;

namespace EditorKit.Avalonia;

public sealed partial class CodeEditor
{
    /// <summary>Avalonia binding for <see cref="Language"/>.</summary>
    public static readonly StyledProperty<EditorLanguage?> LanguageProperty =
        AvaloniaProperty.Register<CodeEditor, EditorLanguage?>(nameof(Language));

    private readonly ViewAnalysis analysisState = new(action => Dispatcher.UIThread.Post(action));
    private readonly LanguagePopup popup = new();
    private readonly DispatcherTimer hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private Point hoverAt;

    /// <summary>Optional capabilities for this view. Reassign to change context or clear to disconnect.</summary>
    public EditorLanguage? Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    /// <summary>Current results, or null while unavailable or waiting. Null does not imply valid text.</summary>
    public LanguageAnalysis? Analysis => analysisState.Current;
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
        analysisState.Changed += syntaxChanged =>
        {
            focusedIssue = -1;
            if (syntaxChanged && Analysis is { } result)
            {
                visual.SetFolds(result.Folds.AsSpan());
                UpdateViewport(Bounds.Size);
                RefreshStyles();
            }
            else InvalidateVisual();
            AnalysisChanged?.Invoke(this, EventArgs.Empty);
        };
        analysisState.Failed += error => LanguageFailed?.Invoke(error);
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
        Cursor = textCursor;
        focusedIssue = -1;
        if (!editing)
        {
            session?.EndSnippet();
            visual.ClearFolds();
            RefreshStyles();
        }
        analysisState.Request(session?.Document, Language?.Analyzer, editing);
    }

    private bool CanSuggest => IsFocused && IsEffectivelyEnabled;

    private void PresentSuggestions(ImmutableArray<CompletionItem> items)
    {
        popup.Suggest(CaretRect, items);
        InvalidateVisual();
        InvalidateMeasure();
    }

    private void AcceptCompletion(CompletionItem item)
    {
        var request = completion;
        ClosePopup();
        if (IsFocused && request is not null && session is not null && request.TryApply(session, item)) Reveal();
    }

    private void PresentFixes(ImmutableArray<QuickFix> actions)
    {
        var message = DiagnosticAtCaret is { } issue ? FixHeading(issue) : "Quick fixes";
        popup.ShowFix(CaretRect, message, actions);
        InvalidateMeasure();
    }

    private void ApplyQuickFix()
    {
        var fix = popup.Fix;
        bool valid = fix is not null && QuickFixesAtCaret.Contains(fix);
        ClosePopup();
        if (IsFocused && valid && fix!.TryApply(Document!)) Reveal();
    }

    private void ClosePopup()
    {
        hoverTimer.Stop();
        CancelRequests();
        if (IsCompletionOpen) InvalidateVisual();
        if (popup.IsVisible) popup.Close();
    }

    private bool PopupKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (completion is not null || popup.IsVisible ||
                                   signatureWorker.IsBusy || navigationWorker.IsBusy || formatWorker.IsBusy || actionWorker.IsBusy))
        {
            ClosePopup();
            return true;
        }
        if (e.KeyModifiers != KeyModifiers.None) return false;
        if (IsQuickFixOpen && e.Key is Key.Up or Key.Down && QuickFixesAtCaret.Length > 1)
        {
            popup.Move(e.Key == Key.Up ? -1 : 1);
            return true;
        }
        if (IsQuickFixOpen && e.Key == Key.Enter)
        {
            ApplyQuickFix();
            return true;
        }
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
            signatureWorker.IsBusy || navigationWorker.IsBusy || formatWorker.IsBusy || actionWorker.IsBusy) return;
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
        if (IsComposing || session is null || Analysis is null) return false;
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

    private IEnumerable<Highlight> Highlights(int line, int start, int end)
    {
        var analysis = Analysis!;
        var palette = Colors;
        int origin = session!.Document.Snapshot.GetOffset(new(line, 0));
        for (int i = analysis.FirstTokenAt(origin + start); i < analysis.Tokens.Length; i++)
        {
            var token = analysis.Tokens[i];
            if (token.Span.Start >= origin + end) break;
            int left = Math.Max(start, token.Span.Start - origin);
            int right = Math.Min(end, token.Span.End - origin);
            if (right > left) yield return new(left, right - left, palette.Token(token.Kind));
        }
    }
}
