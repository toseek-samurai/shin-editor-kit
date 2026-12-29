using Avalonia.Input;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private async Task CheckServicesAsync(Action<string> save)
    {
        ActivateSample(samples.Single(s => s.Name == "Inventory.cs"));
        var doc = current.Document;
        var original = doc.GetText();
        await Until(() => ViewA.Analysis is not null && ViewB.Analysis is not null, "Roslyn context available");
        Check(ViewA.Analysis!.Diagnostics.IsEmpty, "Valid C# fixture");
        var method = doc.Snapshot.GetPoint(original.IndexOf("Quote", StringComparison.Ordinal));
        var call = doc.Snapshot.GetPoint(original.IndexOf("Quote(item", StringComparison.Ordinal));
        var second = doc.Snapshot.GetPoint(original.LastIndexOf("Quote", StringComparison.Ordinal));
        ViewA.Select(call, call);
        // The smoke window does not request OS activation. Target the keyboard after async analysis.
        ViewA.Focus();
        Check(ViewA.IsFocused, "Editor focus before Roslyn definition");
        Press(ViewA, Key.F12);
        await Until(() =>
        {
            Check(ViewA.IsFocused, "Focus lost during Roslyn definition");
            return ViewA.Anchor == method && ViewA.SelectedText == "Quote";
        }, "Roslyn definition");
        Press(ViewA, Key.F12, KeyModifiers.Shift);
        await Until(() => ViewA.Anchor == call, "Roslyn first use");
        Press(ViewA, Key.F12, KeyModifiers.Shift);
        await Until(() => ViewA.Anchor == second, "Roslyn second use");

        var argument = doc.Snapshot.GetPoint(original.IndexOf("0.15m", StringComparison.Ordinal));
        ViewA.Select(argument, argument);
        Press(ViewA, Key.Space, KeyModifiers.Control | KeyModifiers.Shift);
        await Until(() => ViewA.IsSignatureHelpOpen, "Show parameter help");
        await Task.Delay(80);
        save("csharp-signature");
        Press(ViewA, Key.Escape);
        int member = original.IndexOf("Price *", StringComparison.Ordinal);
        ViewA.Select(doc.Snapshot.GetPoint(member), doc.Snapshot.GetPoint(member + 5));
        Type(ViewA, "Pr");
        ViewA.ShowCompletions();
        await Until(() => ViewA.IsCompletionOpen, "Complete a typed property");
        Press(ViewA, Key.Enter);
        Check(doc.GetText() == original, "Completion replaces the prefix");
        ViewA.Undo();
        ViewA.Undo();
        Check(!doc.IsModified, "Restore original C# revision");
        var slow = new DelayedNavigation();
        ViewA.Language = new EditorLanguage { Navigation = slow };
        ViewA.NavigateSymbol();
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        ActivateSample(samples.Single(s => s.Name == "products.pg.sql"));
        ViewA.Focus();
        slow.Finish.SetResult();
        await Until(() => ViewA.Analysis?.Diagnostics.Length == 2 && slow.Returned, "PostgreSQL editor");
        Check(ViewA.Caret == default && !ViewA.IsHoverOpen, "Ignore stale navigation after a context switch");
        Check(ViewA.Analysis!.Diagnostics.Select(d => d.Code).SequenceEqual(["store.unpriced", "NO_INDEX_FOR_FILTER"]),
            "Host validator and index advice");
        await Task.Delay(80);
        save("postgres-catalog");
        TogglePlan();
        await Until(() => ViewA.Analysis?.Diagnostics.Any(d => d.Code == "PG_FILTERED_SEQ_SCAN") == true,
            "Estimated plan marks a relation");
        Check(InspectionRows.Children.Count == 6 && Inspection.IsVisible, "Show plan rows");
        await Task.Delay(100);
        save("postgres-plan");
        doc = current.Document;
        original = doc.GetText();
        int title = original.IndexOf("title", StringComparison.Ordinal);
        ViewA.Select(doc.Snapshot.GetPoint(title - 1), doc.Snapshot.GetPoint(title + 5));
        Type(ViewA, ".");
        Check(!Inspection.IsVisible && !planVisible, "An edit invalidates the plan immediately");
        await Until(() => ViewA.IsCompletionOpen, "Typed PostgreSQL columns");
        Press(ViewA, Key.Down);
        await Task.Delay(80);
        save("postgres-columns");
        Press(ViewA, Key.Enter);
        Check(original == doc.GetText(), "PostgreSQL field insertion");
        ViewA.Undo();
        ViewA.Undo();

        ActivateSample(samples.Single(s => s.Name == "events.ch.sql"));
        ViewA.Focus();
        await Until(() => ViewA.Analysis is not null, "ClickHouse editor");
        Check(ViewA.Analysis!.Diagnostics.IsEmpty, "ClickHouse avoids PostgreSQL hints");
        doc = current.Document;
        int field = doc.GetText().IndexOf("productId", StringComparison.Ordinal);
        ViewA.Select(doc.Snapshot.GetPoint(field - 1), doc.Snapshot.GetPoint(field + 9));
        Type(ViewA, ".");
        await Until(() => ViewA.IsCompletionOpen, "ClickHouse typed columns");
        await Task.Delay(80);
        save("clickhouse-columns");
        Press(ViewA, Key.Escape);
        ViewA.Undo();
        Check(!doc.IsModified, "ClickHouse sample restored");
        Console.WriteLine("Services passed: C# symbols, signatures, stale work, dialects, schemas and custom rules.");
    }

    private sealed class DelayedNavigation : ISymbolNavigationProvider
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Returned;
        public async ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Finish.Task;
            Returned = true;
            return new(new(1, 3), []);
        }
    }
}
