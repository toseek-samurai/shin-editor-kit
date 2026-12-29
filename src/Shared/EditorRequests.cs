using System.Collections.Immutable;
using EditorKit.Core;
#if WINDOWS
namespace EditorKit.Wpf;
#else
namespace EditorKit.Avalonia;
#endif

public sealed partial class CodeEditor
{
    private readonly LanguageWorker<ImmutableArray<QuickFix>> actionWorker = new();
    private ImmutableArray<QuickFix> actionList = [];

    /// <summary>Show local alternatives, or explicitly request language actions. A true result may be pending.</summary>
    public bool ShowQuickFix()
    {
        ClosePopup();
        if (session is not { Selections.Length: 1 } view || IsReadOnly || IsComposing || !CanSuggest) return false;
        var actions = QuickFixesAtCaret;
        if (!actions.IsEmpty) { PresentFixes(actions); return true; }
        if (ActiveLanguage?.CodeActions is not { } provider) return false;
        var basis = view.Document.Snapshot;
        var ranges = view.Selections;
        int start = basis.GetOffset(view.Start);
        var range = view.HasSelection ? new TextSpan(start, basis.GetOffset(view.End) - start) :
            DiagnosticAtCaret?.Span ?? new TextSpan(start, 0);
        actionWorker.Submit(token => provider.GetActionsAsync(basis, range, token), results =>
        {
            if (results.IsDefaultOrEmpty || session != view || view.Document.Snapshot != basis ||
                view.Selections != ranges || ActiveLanguage?.CodeActions != provider || !CanSuggest || IsComposing) return;
            actionList = [.. results.Take(6).Where(f => f.Snapshot == basis && !f.Edits.IsDefaultOrEmpty)];
            if (!actionList.IsEmpty) PresentFixes(actionList);
        }, error => LanguageFailed?.Invoke(error));
        return true;
    }

    private void CancelRequests()
    {
        actionWorker.Cancel();
        actionList = [];
        formatWorker.Cancel();
        completionWorker.Cancel();
        navigationWorker.Cancel();
        signatureWorker.Cancel();
        completion = null;
    }

    /// <summary>Explicit alternatives for the current issue in this editable revision.</summary>
    public ImmutableArray<QuickFix> QuickFixesAtCaret
    {
        get
        {
            if (IsReadOnly || Selections.Length != 1) return [];
            if (!actionList.IsEmpty) return actionList;
            if (DiagnosticAtCaret is not { } diagnostic) return [];
            var primary = diagnostic.Fix;
            if (diagnostic.Alternatives.IsDefaultOrEmpty)
                return primary is not null && primary.Snapshot == Document?.Snapshot ? [primary] : [];
            var actions = ImmutableArray.CreateBuilder<QuickFix>();
            if (primary is not null && primary.Snapshot == Document?.Snapshot) actions.Add(primary);
            foreach (var fix in diagnostic.Alternatives)
            {
                if (actions.Count == 6) break;
                if (fix.Snapshot == Document?.Snapshot) actions.Add(fix);
            }
            return actions.ToImmutable();
        }
    }

    private readonly LanguageWorker<ImmutableArray<CompletionItem>> completionWorker = new();
    private CompletionRequest? completion;

    /// <summary>Query a single empty selection, retaining the selected proposal across progressive results.</summary>
    public void ShowCompletions() => ShowCompletions(isExplicit: true);

    private void ShowCompletions(bool isExplicit)
    {
        ClosePopup();
        if (!CanSuggest || IsReadOnly || IsComposing || ActiveLanguage?.Completion is not { } provider ||
            session is not { HasSelection: false, Selections.Length: 1 } view) return;
        var basis = view.Document.Snapshot;
        var request = new CompletionRequest(basis, basis.GetOffset(Caret)) { IsExplicit = isExplicit };
        completion = request;
        int shown = 0;
        void Publish(ImmutableArray<CompletionItem> items)
        {
            if (!ReferenceEquals(completion, request) || view != session || !CanSuggest || IsComposing ||
                view.Document.Snapshot != basis || ActiveLanguage?.Completion != provider ||
                view.HasSelection || Selections.Length != 1 || basis.GetOffset(Caret) != request.Offset) return;
            if (items.IsDefaultOrEmpty) { completion = null; return; }
            if (items.Length <= shown) return;
            shown = items.Length;
            PresentSuggestions(items);
        }

        if (provider is CompletionSources combined)
        {
            var progress = new Progress<ImmutableArray<CompletionItem>>(Publish);
            completionWorker.Submit(token => combined.CompleteAsync(request, progress, token), Publish, Failed);
        }
        else completionWorker.Submit(token => provider.CompleteAsync(request, token), Publish, Failed);

        void Failed(Exception error)
        {
            if (shown == 0) completion = null;
            LanguageFailed?.Invoke(error);
        }
    }

    private readonly LanguageWorker<string?> formatWorker = new();

    private bool RequestFormat()
    {
        if (ActiveLanguage?.Formatter is not { } formatter || session is not { Selections.Length: 1 } view ||
            view.Document.IsReadOnly) return false;
        ClosePopup();
        var basis = view.Document.Snapshot;
        var ranges = view.Selections;
        int start = view.HasSelection ? basis.GetOffset(view.Start) : 0;
        int end = view.HasSelection ? basis.GetOffset(view.End) : basis.Length;
        var request = new FormatRequest(basis, new(start, end - start), TabSize, view.Document.NewLine);
        formatWorker.Submit(token => formatter.FormatAsync(request, token), result =>
        {
            if (session != view || view.Selections != ranges || view.Document.Snapshot != basis ||
                IsComposing || !AcceptsCommands || ActiveLanguage?.Formatter != formatter || request.TabSize != TabSize) return;
            var caret = view.Caret;
            bool selection = view.HasSelection;
            if (!request.TryApply(view.Document, result)) return;
            var after = view.Document.Snapshot;
            if (selection) view.Select(after.GetPoint(start), after.GetPoint(start + result!.Length));
            else view.MoveTo(after.Clamp(caret));
            Reveal();
        }, error => LanguageFailed?.Invoke(error));
        return true;
    }

}
