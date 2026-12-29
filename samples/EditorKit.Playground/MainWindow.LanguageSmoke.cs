using System.Collections.Immutable;
using Avalonia.Input;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private async Task CheckLanguageAsync(Action<string> save)
    {
        ActivateSample(samples[1]);
        ViewA.Focus();
        var doc = current.Document;
        var original = doc.Snapshot;
        await Until(() => ViewA.Analysis is not null && ViewB.Analysis is not null, "JSON analysis in both views");
        Check(ViewA.Analysis is { Tokens.Length: > 10, Folds.Length: 5, Diagnostics.Length: 0 }, "Palette schema");
        ViewA.Select(new(4, 3), new(4, 3));
        Check(ViewA.ShowHover(), "Documentation at caret");
        await Task.Delay(100);
        save("json-hover");
        Press(ViewA, Key.Escape);
        Check(!ViewA.IsHoverOpen, "Escape dismisses documentation");
        Check(ViewA.ToggleFold(4), "Collapse typography");
        Check(ViewA.VisualLineCount == doc.LineCount - 4 && ViewB.VisualLineCount == doc.LineCount, "Independent folds");
        Press(ViewA, Key.Down);
        Check(ViewA.Caret.Line == 9 && ViewA.PointAt(ViewA.CaretRect.Position) == ViewA.Caret, "Down skips folded lines");
        ViewA.WrapLines = true;
        Check(ViewA.VisualLineCount == doc.LineCount - 4, "Fold survives wrap");
        await Task.Delay(60);
        save("json-fold");
        ViewA.Select(new(6, 0), new(6, 0));
        Check(ViewA.VisualLineCount == doc.LineCount && doc.Snapshot == original, "Selecting a hidden point reveals it");
        ViewA.WrapLines = false;

        TogglePin();
        ViewB.Focus();
        ViewB.ShowCompletions();
        Check(!ViewB.IsCompletionOpen && !CompleteButton.IsEnabled, "No completion in a pinned view");
        ViewA.Focus();
        ViewA.Select(new(4, 2), new(4, 2));
        Type(ViewA, "\n  ");
        ViewA.Select(new(4, 2), new(4, 2));
        Press(ViewA, Key.Space, KeyModifiers.Control);
        await Until(() => ViewA.IsCompletionOpen && ViewA.Analysis is not null, "Explicit completion");
        Press(ViewA, Key.Down);
        await Task.Delay(120);
        save("json-completion");
        Press(ViewA, Key.Escape);
        Check(!ViewA.IsCompletionOpen && doc.GetLine(4) == "  ", "Dismiss without edits");

        Type(ViewA, "\"");
        Type(ViewA, "m");
        await Until(() => ViewA.IsCompletionOpen, "Incomplete key triggers completion");
        Press(ViewA, Key.Enter);
        Check(ViewA.SelectedText == "dark" && doc.GetLine(4) == "  \"mode\": \"dark\",", "Snippet selects default");
        Type(ViewA, "l");
        await Until(() => ViewA.IsCompletionOpen, "Value completion in quoted string");
        Press(ViewA, Key.Tab);
        await Until(() => ViewA.Analysis is not null, "Analyze completed value");
        Check(doc.GetLine(4) == "  \"mode\": \"light\"," && ViewA.Analysis!.Diagnostics.IsEmpty, "Enum replacement");
        ViewA.Undo();
        await Until(() => IssuesButton.IsEnabled, "Bad enum diagnostic");
        Check(ViewA.Analysis?.Diagnostics.Length == 1 && ViewB.Analysis?.Diagnostics.Length == 0, "Pinned diagnostics");
        NextIssue();
        Check(ViewA.Caret.Line == 4 && ViewA.IsHoverOpen, "Navigate to error");
        await Task.Delay(80);
        save("json-error");
        Check(ViewA.QuickFixesAtCaret.Length == 3 && ViewA.TryExecute(EditorCommand.QuickFix), "Choose a JSON alternative");
        Press(ViewA, Key.Down);
        Press(ViewA, Key.Enter);
        Check(doc.GetLine(4).Contains("\"light\""), "Second correction applied explicitly");
        ViewA.Undo();
        ViewA.Undo();
        ViewA.Undo();
        Check(doc.GetLine(4) == "  \"m", "One undo restores the incomplete key");
        ViewA.Undo();
        Check(doc.GetLine(4) == "  \"", "Undo key prefix");
        ViewA.Undo();
        Check(doc.GetLine(4) == "  ", "Undo opening quote");
        TogglePin();
        ViewB.Undo();
        Check(doc.GetText() == original.GetText() && !doc.IsModified, "Undo from another view");

        var slow = new SlowLanguage();
        ViewA.Language = new(slow, slow);
        ViewA.Focus();
        ViewA.Select(default, default);
        ViewA.ShowCompletions();
        await Task.WhenAll(slow.Completing.Task, slow.Analyzing.Task).WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 20; i++) ViewA.ShowCompletions();
        ViewA.Language = PaletteSchema.Language;
        slow.Finish.SetResult();
        await Until(() => ViewA.Analysis?.Tokens.Length > 10 && slow.Returned, "Replaced language finishes");
        await Task.Delay(80);
        Check(!ViewA.IsCompletionOpen && slow.Calls == 1 && ViewA.Analysis!.Diagnostics.IsEmpty, "Ignored stale work");
        ActivateSample(samples[3]);
        Check(ViewA.Analysis is null && ViewB.Analysis is null && !IssuesButton.IsVisible, "Clear on language switch");
        var errors = new List<Exception>();
        ViewA.LanguageFailed += errors.Add;
        var broken = new BrokenLanguage();
        ViewA.Language = new(broken, broken);
        ViewA.Focus();
        Type(ViewA, "a");
        ViewA.ShowCompletions();
        await Until(() => errors.Count == 3, "Trigger, analysis and completion failures reported");
        Check(current.Document.GetText() == "a" && !ViewA.IsCompletionOpen, "Provider failure keeps the edit");
        ViewA.LanguageFailed -= errors.Add;
        ViewA.Language = null;
        ViewA.Undo();
        int calls = 0;
        ViewA.Highlighter = _ => { calls++; return []; };
        ViewA.Language = new(broken);
        await Until(() => ViewA.Analysis is not null, "Analysis with no tokens");
        calls = 0;
        ViewA.RefreshStyles();
        await Until(() => calls > 0, "Empty token stream keeps host highlighting");
        ViewA.Highlighter = null;
        ViewA.Language = null;
        await CheckCommandsAsync();
        Console.WriteLine("JSON language smoke passed: folds, completion, snippets, diagnostics, cancellation.");
        await CheckOrbitAsync(save);
        await CheckInjectionsAsync(save);
    }

    private async Task CheckCommandsAsync()
    {
        var doc = current.Document;
        ViewA.Focus();
        ViewA.AutoPairBrackets = true;
        Type(ViewA, "(");
        Check(doc.GetText() == "()" && ViewA.Caret.Column == 1, "Opt-in bracket typing");
        Press(ViewA, Key.Back);
        Check(doc.Length == 0, "Paired backspace");
        ViewA.AutoPairBrackets = false;

        var templates = new Templates();
        ViewA.Language = new(Completion: templates);
        Type(ViewA, "x");
        await Until(() => templates.Explicit.HasValue, "Typing requested completion");
        Check(templates.Explicit == false, "Typing is not an explicit command");
        Press(ViewA, Key.Escape);
        ViewA.Undo();
        var later = new SlowLanguage();
        ViewA.Language = new(Completion: new CompletionSources(templates, later));
        ViewA.ShowCompletions();
        await Until(() => ViewA.IsCompletionOpen && later.Completing.Task.IsCompleted, "Local results before slow provider");
        Check(templates.Explicit == true, "Explicit completion reached both providers");
        Press(ViewA, Key.Down);
        later.Finish.SetResult();
        await Until(() => later.Returned, "Slow provider returned");
        await Task.Delay(80);
        Press(ViewA, Key.Enter);
        Check(ViewA.SelectedText == "name", "Progress preserves the selected template");
        Type(ViewA, "total");
        Press(ViewA, Key.Tab);
        Check(ViewA.SelectedText == "value", "Next field follows a longer edit");
        Press(ViewA, Key.Tab, KeyModifiers.Shift);
        Check(ViewA.SelectedText == "total", "Previous field");
        Press(ViewA, Key.Escape);
        ViewB.Undo();
        ViewB.Undo();
        Check(doc.Length == 0, "Peer undo restored the buffer");

        ViewA.Language = PaletteSchema.Language;
        Type(ViewA, "{\"version\":2}");
        Check(ViewA.TryExecute(EditorCommand.Format), "Format requested");
        await Until(() => doc.LineCount == 3, "Format returned asynchronously");
        ViewB.Undo();
        Check(doc.GetText() == "{\"version\":2}", "Single format undo");
        ViewB.Undo();
        ViewA.Language = null;
        Console.WriteLine("Commands passed: brackets, progressive suggestions, field traversal, format and undo.");
    }

    private sealed class Templates : ICompletionProvider
    {
        public bool? Explicit { get; private set; }
        public bool IsTrigger(char typed) => typed == 'x';
        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
        {
            Explicit = request.IsExplicit;
            return new([new("first", default, "first"),
                new("assignment", default, "name = value", Placeholder: new(0, 4)) { AdditionalStops = [new(7, 5)] }]);
        }
    }

    private async Task CheckInjectionsAsync(Action<string> save)
    {
        ActivateSample(samples.Single(s => s.Name == "notebook.md"));
        ViewA.Focus();
        var doc = current.Document;
        string original = doc.GetText();
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 1 && ViewB.Analysis is not null, "Fenced JSON ready");
        NextIssue();
        Check(Language.Text == "Markdown / JSON" && ViewA.IsQuickFixOpen, "Issue jumps inside JSON");
        await Task.Delay(100);
        save("notebook-fix");
        Press(ViewA, Key.Enter);
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 0, "Embedded correction published");
        Check(doc.GetText() == original.Replace("\"Dark\"", "\"dark\""), "Only the JSON literal changed");
        ViewB.Undo();
        Check(doc.GetText() == original && !doc.IsModified, "Undo from sibling pane");
        await Until(() => ViewA.Analysis?.Languages.Length > 2, "Nested scopes restored");
        Check(ViewA.ToggleFold(4), "Fold fenced block");
        var nested = doc.Snapshot.GetPoint(original.IndexOf("p.title", StringComparison.Ordinal) + 3);
        ViewA.Select(nested, nested);
        Check(Language.Text == "Markdown / SQL" && ViewA.ShowHover(), "Hover through two projections");
        Press(ViewA, Key.Escape);
        Check(ViewA.ToggleFold(4), "Reopen fenced block");

        ActivateSample(samples.Single(s => s.Name == "catalog.js"));
        doc = current.Document;
        original = doc.GetText();
        ViewA.Focus();
        TogglePin();
        int field = original.IndexOf("p.title", StringComparison.Ordinal) + 2;
        ViewA.Select(doc.Snapshot.GetPoint(field - 1), doc.Snapshot.GetPoint(field + 5));
        Type(ViewA, ".");
        await Until(() => ViewA.IsCompletionOpen && Language.Text == "JavaScript / SQL", "Alias column list");
        Press(ViewA, Key.Down);
        await Task.Delay(100);
        save("sql-columns");
        Press(ViewA, Key.Tab);
        Check(doc.GetText() == original, "Only the column name was replaced");
        ViewA.Undo();
        ViewA.Undo();
        int local = original.IndexOf("${productId}", StringComparison.Ordinal) + 2;
        ViewA.Select(doc.Snapshot.GetPoint(local), doc.Snapshot.GetPoint(local + "productId".Length));
        Type(ViewA, "p");
        await Until(() => ViewA.IsCompletionOpen && ViewA.Analysis is not null, "JavaScript suggestions");
        Check(Language.Text == "JavaScript", "Interpolation belongs to JavaScript");
        await Task.Delay(100);
        save("js-bindings");
        Press(ViewA, Key.Enter);
        Check(doc.GetText() == original && ViewB.Document!.GetText() == original, "Binding without template damage");
        ViewA.Undo();
        ViewA.Undo();
        TogglePin();
        Check(!doc.IsModified, "Injection transactions restored");
        Console.WriteLine("Injection smoke passed: Markdown, JSON, SQL, JS expressions, undo and pins.");
    }

    private async Task CheckOrbitAsync(Action<string> save)
    {
        ActivateSample(samples.Single(s => s.Name == "routes.orbit"));
        var doc = current.Document;
        var before = doc.Snapshot;
        ViewA.Focus();
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 1, "Orbit analysis");
        TogglePin();
        NextIssue();
        Check(ViewA.IsQuickFixOpen && FixButton.IsVisible && ViewA.Caret == new TextPoint(3, 5), "Preview correction");
        await Task.Delay(100);
        save("orbit-fix");
        Press(ViewA, Key.Escape);
        Check(!ViewA.IsQuickFixOpen && doc.Snapshot == before, "Dismiss without mutation");
        Press(ViewA, Key.OemPeriod, KeyModifiers.Control);
        Check(ViewA.IsQuickFixOpen, "Quick fix shortcut");
        Press(ViewA, Key.Enter);
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 0, "Reanalyze after correction");
        Check(doc.GetLine(3) == "  to Luna" && ViewB.Document!.Snapshot == before, "Pinned revision unaffected");
        ViewB.Focus();
        ViewB.Select(new(3, 5), new(3, 5));
        Check(!ViewB.ShowQuickFix(), "Read-only correction blocked");
        ViewA.Focus();
        ViewA.Select(new(3, 5), new(3, 9));
        Type(ViewA, "T");
        await Until(() => ViewA.IsCompletionOpen, "Station suggestions");
        Press(ViewA, Key.Down);
        await Task.Delay(80);
        save("orbit-completion");
        Press(ViewA, Key.Tab);
        Check(doc.GetLine(3) == "  to Titan", "Selected station");
        ViewA.Undo();
        ViewA.Undo();
        TogglePin();
        ViewB.Undo();
        Check(!doc.IsModified && doc.GetText() == before.GetText(), "Cross-view fix undo");
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 1, "Restored issue");
        NextIssue();
        Check(ViewA.IsQuickFixOpen, "Reopen action");
        ViewB.Select(default, default);
        Type(ViewB, "#");
        Check(!ViewA.IsQuickFixOpen && ViewA.QuickFixAtCaret is null, "Edit in B cancels A action");
        ViewB.Undo();
        Console.WriteLine("Orbit smoke passed: host catalog, fixes, pinned and stale views.");
    }

    private static async Task Until(Func<bool> test, string label)
    {
        for (int i = 0; i < 200 && !test(); i++) await Task.Delay(25);
        Check(test(), label);
    }

    private sealed class BrokenLanguage : ICompletionProvider, ILanguageAnalyzer
    {
        public bool IsTrigger(char typed) => throw new InvalidOperationException("trigger");
        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token) =>
            snapshot.Length == 0 ? new(new LanguageAnalysis()) : throw new InvalidOperationException("analysis");
        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token) =>
            throw new InvalidOperationException("completion");
    }

    // Intentionally ignores cancellation to exercise the view's last-request guard.
    private sealed class SlowLanguage : ICompletionProvider, ILanguageAnalyzer
    {
        public readonly TaskCompletionSource Completing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Analyzing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Returned;
        public int Calls;

        public async ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            Completing.TrySetResult();
            await Finish.Task;
            Returned = true;
            return [new("obsolete", new(request.Offset, 0), "obsolete")];
        }

        public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token)
        {
            Analyzing.TrySetResult();
            await Finish.Task;
            return new() { Diagnostics = [new(default, "obsolete")] };
        }
    }
}
