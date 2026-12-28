# Embed EditorKit

Start with [the local packages](stage-2.md#install-locally). This is a .NET 10 preview. Each package includes XML documentation for IDE completion. No account, registration, network or background process is required.

| Need | Reference | Responsibility |
| --- | --- | --- |
| Nonvisual language tools, native host, immutable text | EditorKit.Core | Document, editing session, history, language contracts |
| Native desktop control | EditorKit.Avalonia | Includes Core; the application chooses Avalonia.Desktop and theme |
| Native Windows control | EditorKit.Wpf | [WPF XAML and host lifecycle](stage-6.md#embed-in-wpf); no Avalonia dependency |
| Windows Forms | Either desktop adapter | [ElementHost or WinFormsAvaloniaControlHost](stage-6.md#embed-in-winforms) |
| Local JSON | EditorKit.Json | Includes Core; never pulls in Avalonia |
| Markdown fences | EditorKit.Markdown | Includes Core and Markdig; the host selects child languages |
| JavaScript tagged templates | EditorKit.JavaScript | Includes Core and Acornima; the SQL adapter is optional |
| C# | EditorKit.CSharp | [Roslyn, call help and local symbols](stage-5.md#c-with-roslyn) |
| SQL | EditorKit.Sql | [Dialects, host catalog and validators](stage-5.md#supply-sql-metadata) |
| PostgreSQL estimated plans | EditorKit.Sql | [Bind a supplied JSON plan to a snapshot](stage-5.md#postgresql-query-plans) |
| External language server | EditorKit.Lsp | [Trusted stdio session and rename preview](lsp.md), no bundled server |
| Your language | Core only | See [Orbit](../samples/EditorKit.Orbit/OrbitLanguage.cs); this sample is not a NuGet dependency |

## First view

[The package example](package.md) uses a native Avalonia desktop application. For XAML:

```xml
<editor:CodeEditor xmlns:editor="using:EditorKit.Avalonia"
                   Document="{Binding Source}" Language="{Binding Language}"
                   ShowLineNumbers="True" WrapLines="True" TabSize="2" />
```

```csharp
using EditorKit.Core;
using EditorKit.Json;

public sealed class BufferModel
{
    public EditorDocument Source { get; } = new("{}");
    public EditorLanguage Language { get; } = JsonLanguage.Create();
}
```

Set the data context in the host. Use the same document for split views. Reuse a language instance only for the same context. Assign a new one when the allowed vocabulary or schema changes. Use `EditorDocument.ReadOnly(Source.Snapshot)` to pin a view. Do not bind a second mutable string to the same buffer.

## Ownership and lifecycle

- Construct documents independently of the UI. Attach and change views on the UI thread. Use that same thread as the sole writer while documents have attached views. Direct Core users dispose their own `EditorSession`; the Avalonia control manages its session on attachment and detachment.
- Wait until attachment for selection, caret geometry and search highlights. Assigning a new document resets the view. Edits clear old search and analysis results. On a worker, hold a snapshot, not a view. Before posting results verify request identity, snapshot **and** view/context. Cancel on replacement and closure. See [Find in Playground](../samples/EditorKit.Playground/MainWindow.Find.cs).
- To save, capture a snapshot, write that snapshot with the host's encoding and persistence policy, and call `document.MarkSaved(snapshot)` on the writer after success. A subsequent edit stays dirty. Never call back into a write from `Changed`. A direct transaction larger than the history budget can evict its own undo entry. Search replacements and language proposals reject oversized changes instead.
- The model counts UTF-16 units, not bytes or pixels. Lines and columns are zero-based; the end of a range is exclusive. A literal CRLF is one line ending. Use `GetOffset`, `GetPoint` and `Clamp` for conversions, and `PointAt` for screen hit testing. A visual row is not a logical line.
- Listen to `AnalysisChanged` and inspect `Analysis` on the UI thread. A null result is pending or unavailable. Use `Diagnostic.Code` for program logic and `Message` for display. Do not log document contents or raw extension exceptions. Treat providers as trusted in-process code; they are not sandboxed.

## Multiple selections

An attached control exposes immutable `Selections`, `PrimaryIndex`, `SetSelections` and `AddSelection`.
Use `SelectionChanged` to update a status bar. The primary range still drives `Caret`, `Anchor`, `CaretRect` and `SelectedText`.
Call `SelectAllMatches()` for existing search results or await `SelectNextOccurrenceAsync()` /
`SelectAllOccurrencesAsync()` on the UI thread for literal selection. A document switch, an edit or new selection cancels pending work.

For a nonvisual host, use just EditorKit.Core:

```csharp
using EditorKit.Core;

var document = new EditorDocument("red + red");
using var view = new EditorSession(document);
view.SetSelections([
    new EditorSelection(new(0, 9), new(0, 6)),
    new EditorSelection(new(0, 0), new(0, 3))
], primaryIndex: 0);

// Values follow document order. The primary is still the right-hand range.
if (!view.TryInsertEach(["blue", "green"]) || document.GetText() != "blue + green")
    throw new InvalidOperationException();
view.Undo();
if (view.PrimaryIndex != 1 || !view.Selections[1].IsReversed || document.IsModified)
    throw new InvalidOperationException();
```

Use `Insert` for identical text, `TryInsertEach` for distinct literal values and `TryPaste` for plain-text
line distribution. `CopyText()` combines nonempty ranges. Do not create a second session to drive
an attached control: each session owns its own selections. See [interaction and limits](stage-2.md#multiple-selections).

## Write a provider

This minimal catalog completion only offers a value at the start of an empty logical line. It requires Core, not Avalonia. Both the list and the insertion range belong to the request.

```csharp
using System.Collections.Immutable;
using EditorKit.Core;

public sealed class EmptyLineCatalog(string name) : ICompletionProvider
{
    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(
        CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var point = request.Snapshot.GetPoint(request.Offset);
        ImmutableArray<CompletionItem> items = request.Snapshot.GetLineLength(point.Line) == 0
            ? [new CompletionItem(name, new TextSpan(request.Offset, 0), name)]
            : [];
        return ValueTask.FromResult(items);
    }
}
```

Assign `new EditorLanguage(Completion: new EmptyLineCatalog("Luna"))` to the view. Invoke explicitly with Ctrl+Space. Implement `IsTrigger` only for cheap input-thread decisions. Analysis is independently optional. Return a new immutable result per revision or reuse one for exactly the same snapshot and context. An empty token stream leaves the host line colorizer active.

For a richer example, [Orbit](../samples/EditorKit.Orbit/OrbitLanguage.cs) combines both contracts. A workspace supplies a catalog, for example `OrbitLanguage.Create("Terra", "Luna", "Europa")`. Type `rou` on an empty line and accept the route template. In a route, `from` and `to` use stations, `mode` uses flight profiles and `speed` validates a positive decimal. The sample accepts one field per line and whole-line # comments. It does not execute programs. Limits: 4,096 lines, 4,096 units per line and 262,144 total units.

## Display diagnostics

For services with asynchronous reports inspect `Analysis?.HasDiagnosticReport == true` before
interpreting an empty list. A provider implementing `IVersionedDiagnostics` can publish a bounded
replacement report for an exact snapshot. The control subscribes while attached and refreshes
annotations without reopening folds or cancelling completion. Return an uninitialized array for
an unavailable report and an initialized empty array for an explicitly clean report.

Set `ShowInlineDiagnostics` to false to hide the end-of-line text in one control. The
gutter markers (when line numbers are visible), underlines and keyboard navigation remain available.
Use `GoToNextDiagnostic(backwards: true)` for reverse navigation, or `GoToDiagnostic(index)` with the
index in the **current** `Analysis.Diagnostics`. Check analysis identity before using a stored index.
Read `DiagnosticAtCaret` after navigation to distinguish multiple problems sharing an offset.
Use `HighestDiagnosticSeverity` for a status indicator, and `AnalysisChanged` to distinguish pending
analysis from a completed revision with no issues.

The control prepares an index on the analysis worker. A nonvisual host can also use Core directly:

```csharp
using EditorKit.Core;

var snapshot = new EditorDocument("x = ").Snapshot;
var index = new DiagnosticIndex(snapshot, [
    new Diagnostic(new TextSpan(4, 0), "Value expected.") { Code = "missing-value" },
    new Diagnostic(new TextSpan(4, 0), "Incomplete line.", DiagnosticSeverity.Warning)
]);
int first = index.Navigate(0);
int second = index.Navigate(4, currentIndex: first);
if (index.Items[second].Severity != DiagnosticSeverity.Warning || index.OnLine(0).Count != 2)
    throw new InvalidOperationException();
```

Give each provider result a nonempty message and a valid absolute UTF-16 span. Keep entries in
source order. The index ignores invalid spans and empty messages, and sorts unordered input stably.
`At(offset)` returns the first covering diagnostic, including a zero-width issue at its exact offset.
`FirstCandidate(offset)` skips the prefix that ends before a visible range. Check individual intersections
after that point; earlier spans can enclose later ones. Release the index with the associated revision.

## Offer explicit fixes

An analyzer attaches a stable code and a correction to a diagnostic. This example assumes an existing spelling error at a valid span:

```csharp
var problem = new Diagnostic(span, "Station names are case-sensitive.")
{
    Code = "orbit.value",
    Fix = new QuickFix("Use Luna", snapshot,
        new TextEdit(snapshot.GetPoint(span.Start), snapshot.GetPoint(span.End), "Luna"))
};
```

With a focused view, use Ctrl+. (also Cmd+. on macOS) or call `ShowQuickFix()`. Enter or click to accept; Escape dismisses. A host can also render its own preview from `fix.Edits`. Only offer the current diagnostic for the current context. `fix.TryApply(document)` checks revision, writability, non-overlap, text-element boundaries and combined undo cost, but cannot infer host permissions. It never runs a command. Multiple edits use the **original** coordinates and commit together.

See [language limits](stage-3.md), [language injections](stage-4.md), [measurements](performance.md) and [glossary](../GLOSSARY.md).
