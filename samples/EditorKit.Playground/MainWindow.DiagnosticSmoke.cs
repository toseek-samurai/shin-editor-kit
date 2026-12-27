using System.Collections.Immutable;
using Avalonia;
using Avalonia.Input;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private async Task CheckDiagnosticsAsync(Action<string> save)
    {
        ActivateSample(samples[1]);
        ViewA.Focus();
        ViewB.ScrollToLine(0);
        var doc = current.Document;
        var original = doc.Snapshot;
        TogglePin();
        const string extra = "  \"mode\": \"Dark\",\n  \"version\": 3,\n";
        doc.ApplyEdits(original,
            new TextEdit(new(4, 0), new(4, 0), extra),
            new TextEdit(new(5, 15), new(5, 19), "mono"),
            new TextEdit(new(12, 5), new(12, 11), "lifted"));
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 4 && ViewB.Analysis is not null, "Inline JSON issues");
        Check(ViewB.Analysis!.Diagnostics.IsEmpty && ViewB.Document!.Snapshot == original, "Pinned diagnostics are local");
        var withIssues = doc.Snapshot;
        ViewA.Select(default, default);
        await Task.Delay(90);
        save("inline-issues");

        Press(ViewA, Key.F8);
        Check(ViewA.Caret.Line == 4 && ViewA.IsQuickFixOpen, "F8 reveals first fix");
        Press(ViewA, Key.F8);
        Check(ViewA.Caret.Line == 5 && ViewA.IsHoverOpen &&
              ViewA.DiagnosticAtCaret?.Severity == DiagnosticSeverity.Warning, "F8 advances to warning");
        Press(ViewA, Key.F8, KeyModifiers.Shift);
        Check(ViewA.Caret.Line == 4 && ViewA.IsQuickFixOpen, "Reverse navigation");
        Press(ViewA, Key.Escape);
        Check(ViewA.ToggleFold(6), "Collapse block containing a diagnostic");
        ViewA.Select(new(6, 0), new(6, 0));
        Press(ViewA, Key.F8);
        Check(ViewA.VisualLineCount == doc.LineCount && ViewA.Caret.Line == 7 &&
              ViewA.IsQuickFixOpen, "Issue navigation reveals a folded range");
        Press(ViewA, Key.Escape);

        var end = new TextPoint(4, doc.GetLineLength(4));
        ViewA.Select(end, end);
        var caret = ViewA.CaretRect;
        var label = ViewA.TranslatePoint(new Point(caret.X + 30, caret.Center.Y), this)!.Value;
        Gesture(label, label, KeyModifiers.None);
        Check(ViewA.IsQuickFixOpen && ViewA.DiagnosticAtCaret?.Code == "json.value", "Click inline label");
        Press(ViewA, Key.Escape);
        ViewA.ShowInlineDiagnostics = false;
        Gesture(label, label, KeyModifiers.None);
        Check(!ViewA.IsQuickFixOpen && ViewA.Caret == end && ViewA.CaretRect == caret &&
              ViewB.ShowInlineDiagnostics, "Hidden labels have no hit zone or layout impact");
        var margin = ViewA.TranslatePoint(new Point(7, caret.Center.Y), this)!.Value;
        Gesture(margin, margin, KeyModifiers.None);
        Check(ViewA.IsQuickFixOpen && doc.Snapshot == withIssues, "Gutter previews without editing");
        Press(ViewA, Key.Escape);
        ViewA.ShowInlineDiagnostics = true;
        ToggleTheme();
        await Task.Delay(90);
        save("inline-light");
        ToggleTheme();

        TogglePin();
        TogglePin();
        await Until(() => ViewB.Analysis?.Diagnostics.Length == 4, "Pinned input analyzed");
        ViewB.Focus();
        ViewB.Select(default, default);
        Press(ViewB, Key.F8);
        Check(ViewB.IsHoverOpen && !ViewB.IsQuickFixOpen && ViewB.QuickFixAtCaret is null, "Read-only navigation");
        Press(ViewB, Key.Escape);
        ViewA.Focus();
        ViewA.Undo();
        Check(!doc.IsModified && ViewA.DiagnosticAtCaret is null && !ViewA.GoToNextDiagnostic(),
            "Stale issues disappear immediately");
        TogglePin();

        ActivateSample(samples[3]);
        ViewA.Focus();
        Type(ViewA, "key");
        ViewA.Language = new(new SharedOffsetIssues());
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 3, "Multiple issues at one position");
        ViewA.Select(default, default);
        Press(ViewA, Key.F8);
        Check(ViewA.QuickFixAtCaret?.Title == "Use alpha", "First proposal at shared offset");
        Press(ViewA, Key.F8);
        Check(ViewA.QuickFixAtCaret?.Title == "Use beta", "Second proposal at shared offset");
        Press(ViewA, Key.Enter);
        Check(current.Document.GetText() == "beta" && !ViewA.IsQuickFixOpen, "Only the displayed proposal is applied");
        ViewA.Undo();
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 3, "Regenerated ties after undo");
        ViewA.Select(default, default);
        Press(ViewA, Key.F8, KeyModifiers.Shift);
        Check(ViewA.Caret == current.Document.End && ViewA.DiagnosticAtCaret?.Code == "end" &&
              ViewA.IsHoverOpen, "Reverse wrap reaches a zero-width EOF issue");
        ViewA.Language = null;
        Check(!ViewA.IsHoverOpen && ViewA.DiagnosticAtCaret is null, "Removing a provider drops navigation");
        ViewA.Undo();
        Check(current.Document.Length == 0, "Scratch sample restored");

        ActivateSample(samples[4]);
        ViewA.Language = new(new DenseIssues());
        ViewA.Focus();
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 100_000, "Index large diagnostic set");
        Check(ViewA.HighestDiagnosticSeverity == DiagnosticSeverity.Information, "Informational status");
        Press(ViewA, Key.F8, KeyModifiers.Shift);
        Check(ViewA.Caret == new TextPoint(99_999, 1), "Jump to last diagnostic");
        Press(ViewA, Key.Escape);
        await Task.Delay(120);
        Check(ViewA.CachedLines is > 0 and < 100 && ViewA.FirstVisibleLine > 99_900, "Viewport-only diagnostics");
        Console.WriteLine($"100k diagnostics: {ViewA.CachedLines} retained rows, {ViewA.LastDrawMilliseconds:F2} ms CPU draw");
        ViewA.Language = null;
        Console.WriteLine("Inline diagnostics passed: pointer, folds, F8, pins, same-offset fixes and EOF.");
    }

    private sealed class DenseIssues : ILanguageAnalyzer
    {
        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
        {
            var issues = ImmutableArray.CreateBuilder<Diagnostic>(snapshot.LineCount);
            for (int i = 0; i < snapshot.LineCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                issues.Add(new(new(snapshot.GetOffset(new(i, 1)), 6), "Sample", DiagnosticSeverity.Information));
            }
            return new(new LanguageAnalysis { Diagnostics = issues.MoveToImmutable() });
        }
    }

    private sealed class SharedOffsetIssues : ILanguageAnalyzer
    {
        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
        {
            var span = new TextSpan(0, snapshot.Length);
            return new(new LanguageAnalysis
            {
                Diagnostics =
                [
                    new(span, "First", DiagnosticSeverity.Warning)
                    {
                        Fix = new QuickFix("Use alpha", snapshot, new TextEdit(default, snapshot.End, "alpha"))
                    },
                    new(span, "Second")
                    {
                        Fix = new QuickFix("Use beta", snapshot, new TextEdit(default, snapshot.End, "beta"))
                    },
                    new(new(snapshot.Length, 0), "At end of input", DiagnosticSeverity.Information) { Code = "end" }
                ]
            });
        }
    }
}
