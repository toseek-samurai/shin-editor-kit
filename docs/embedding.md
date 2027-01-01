# Embed Shin EditorKit

Start with the [quickstart and package map](package.md). The editor targets .NET 10. Each library includes XML documentation for IDE completion. No account, registration, network or background process is required for basic editing.

| Need | Reference | Responsibility |
| --- | --- | --- |
| Nonvisual language tools, native host, immutable text | Shin.EditorKit.Core | Document, editing session, history, language contracts |
| Native desktop control | Shin.EditorKit.Avalonia | Includes Core; the application chooses Avalonia.Desktop and theme |
| Native Windows control | Shin.EditorKit.Wpf | [WPF XAML and host lifecycle](stage-6.md#embed-in-wpf); no Avalonia dependency |
| Windows Forms | Either desktop adapter | [ElementHost or WinFormsAvaloniaControlHost](stage-6.md#embed-in-winforms) |
| Local JSON | Shin.EditorKit.Json | Includes Core; never pulls in Avalonia |
| Markdown fences | Shin.EditorKit.Markdown | Includes Core and Markdig; the host selects child languages |
| JavaScript | Shin.EditorKit.JavaScript | [Function bodies](#javascript-function-bodies) or tagged templates; the SQL adapter is optional |
| C# | Shin.EditorKit.CSharp | [Roslyn, call help and local symbols](stage-5.md#c-with-roslyn) |
| SQL | Shin.EditorKit.Sql | [Dialects, host catalog and validators](stage-5.md#supply-sql-metadata) |
| PostgreSQL estimated plans | Shin.EditorKit.Sql | [Bind a supplied JSON plan to a snapshot](stage-5.md#postgresql-query-plans) |
| External language server | Shin.EditorKit.Lsp | [Trusted stdio session and rename preview](lsp.md), no bundled server |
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

See [commands and extensions](stage-7.md) for remapping keys, custom palettes, formatting, gutter markers and combining providers.

## Side-by-side comparison

Compare two immutable snapshots on a worker. Each change pairs zero-based
logical line ranges; a zero count marks the insertion point on that side,
possibly past the last line. Line terminators participate. Snapshots may
belong to independent documents.

```csharp
var before = left.Snapshot;
var after = right.Snapshot;
var blocks = await Task.Run(() => LineComparison.Compare(before, after, token), token);
if (left.Snapshot != before || right.Snapshot != after) return;
foreach (var change in blocks)
    Console.WriteLine($"{change.BeforeStart}: -{change.BeforeCount} +{change.AfterCount}");
```

Use these ranges for navigation or gutter markers, not for merging changes.
The comparison uses unique anchors; repeated text can share a larger block.
Above 100,000 lines or 4 Mi UTF-16 units per side, different text is represented
as one block. Cancel queued work on tab replacement and discard stale results.

## Multiple selections

An attached control exposes immutable `Selections`, `PrimaryIndex`, `SetSelections` and `AddSelection`.
Use `SelectionChanged` to update a status bar. The primary range still drives `Caret`, `Anchor`, `CaretRect` and `SelectedText`.
Call `SelectAllMatches()` for existing search results or await `SelectNextOccurrenceAsync()` /
`SelectAllOccurrencesAsync()` on the UI thread for literal selection. A document switch, an edit or new selection cancels pending work.

For a nonvisual host, use just Shin.EditorKit.Core:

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

## Use a host context

The host supplies declarations, permissions and scoped data. The language packages
own parsing, completion ranges, signature help and identifier edits. Replace the
context when access changes. Use `language.HighlightOnly()` for a read-only
comparison without current metadata hovers, fixes or diagnostics.

### JavaScript function bodies

Use this mode for code that permits `return` and `await` at the outer level.
For a module with a tagged template use [language injections](stage-4.md).

```csharp
using EditorKit.JavaScript;

var shared = new JavaScriptContext(
    [new("session.region.code", "string")],
    [new("store.find", "Product",
        [new("filter", [new("id", "number") { Required = true }], InitialValue: "request")],
        [new("name", "string"), new("tags", "array")], IsAsync: true)]);
var current = new JavaScriptContext([
    new("request", "object") { AdditionalProperties = false },
    new("request.id", "number", "Public item identifier")
], parent: shared) { CheckHostReferences = true };
var language = JavaScriptLanguage.CreateFunctionBody(current);
```

Share the base across documents with identical grants. A local layer can replace a
function by exact path with a more specific result without rebuilding the base.
For example, after `const p = await store.find(request);` the receiver `p.`
offers `name` and `tags`. A path like `items[].id` describes an array element.
Use `new JavaScriptMember("session.labels", "string") { Key = "region-id" }`
for a literal key. The editor generates bracket access instead of a subtraction.
Only use trusted example source in `InitialValue`.

`CheckHostReferences` opts into hover details and advisory diagnostics for
direct member reads. Set `AdditionalProperties = false` **only** on records whose
full set of keys is known. Omit it for truncated catalogs, dynamic maps or
schemas with pattern keys. For example, `request.notice` is an unknown member
(`js.member`), and `requst.id` is a likely host-name typo (`js.name`). A unique
close spelling can offer a one-revision quick fix. The provider skips dynamic
keys, shadowed names and writes. It is not a general unbound-variable lint pass.
Checks use the function-body parse and never evaluate user code.

For navigation call `current.CallAt(snapshot, offset, cancellationToken)` and
map the returned function's path to a host object. Check document and context
identity again before using an asynchronous result. `function.Invocation`
provides a complete expression for an explicit insert command. No code runs.
The function-body adapter is a bounded syntax and static binding service
(65,536 UTF-16 units), not a full type checker or runtime sandbox.

### Return contracts

An async function body can have an optional JSON Schema for its return value.
Set it on the document's own context, not the shared catalog. Starting with
RC.11 the context detaches the element on assignment. On RC.10 and earlier
pass a detached element (for example, `document.RootElement.Clone()`).
Changing the contract requires a new language, even if the source does not change.

```csharp
using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;

var context = new JavaScriptContext([new("product.name", "string") { Required = true }])
{
    OutputSchema = JsonElement.Parse("""{"type":"object","required":["name"]}""")
};
var language = JavaScriptLanguage.CreateFunctionBody(context);
var source = new EditorDocument("return {name:product.name};").Snapshot;
var service = (IJavaScriptAnalyzer)language.Analyzer!;
var proposal = service.InferOutput(source, CancellationToken.None);
```

Normal analysis checks explicit returns against declared types, required keys,
closed objects, arrays, local references and simple alternatives. Warnings use
`js.return.*` codes and point into the source. Syntax failures stay separate.
Unknown expressions are not proof of a contradiction. This is not a complete
type checker, control-flow proof, or JSON Schema validator. The host must still
validate actual results.

Generate a proposal only on demand on a worker. Literals, locals, known inputs,
declared calls, simple array projections and conditional returns contribute types,
never literal values. Unknown fields, dynamic spreads, empty arrays and possible
fall-through can leave `Incomplete` true. Limit failures or broken syntax can
return null. Restrict incomplete proposals to inspection. Recheck the source
snapshot, context and contract before an explicit replacement; inferred types do
not preserve descriptions, constraints or all original contract details.

For scalar arrays declare both the container and element, for example
`new JavaScriptMember("input.tags", "array | null")` and
`new JavaScriptMember("input.tags[]", "string")`. For records use fields such
as `rows[].id`. A projection like
`(input.tags ?? []).filter(Boolean).map(tag => tag.trim())` then yields an
array of strings. A lone empty array provides no element type.

Use `JavaScriptMember.AdditionalProperties` on an object or array element
declaration to distinguish explicitly open and closed records. In the
TypeScript provider a record with known fields and additional keys retains
the named types and an unknown string index. Unknown keys are not permission
to fill in a concrete value type or apply an incomplete proposal.

The analyzer joins only paths that continue past an `if` or `try/catch`.
It follows simple assignments, selected string and array methods, and
synchronous functions with plain parameters or flat object patterns.
Inline projections use the current scope. Named helpers receive argument
shapes, not assumed values for captured locals. Dynamic keys, unproven
mutations, recursion, async callbacks and complex control flow may leave
part or all of a result unknown. A proposal is not an execution trace.

`proposal.Gaps` classifies partial results without copying any source or values.
`proposal.CallPaths` lists up to 64 distinct static calls to declared functions
in the current body, not runtime dependencies. A host may use this on an
explicit action to obtain missing type declarations, build a new context overlay,
and run inference again on the same revision. Apply normal authorization,
cancellation and work limits to all external reads. Do not fetch while typing.

For a synchronous host observer such as a trace sink, set
`JavaScriptFunction.PreservesBindings` only if it cannot mutate arguments or
reenter the script. Standalone calls with simple reads then preserve inferred
locals. Calls with assignments, nested calls or a shadowed root do not qualify.
This declaration describes inference only; it grants no runtime permissions.

### Optional TypeScript inference

Keep normal typing on the in-process JavaScript analyzer. For an explicit
return-type check, add the [optional runtime](packaging.md#optional-typescript-runtime)
alongside the JavaScript library. Pin both to the same version:

```xml
<PackageReference Include="Shin.EditorKit.JavaScript" Version="[1.0.0-rc.10]" />
<PackageReference Include="Shin.EditorKit.TypeScript.Runtime" Version="[1.0.0-rc.10]" />
```

Create the provider once on a background thread. The factory verifies the
app-local payload before use; no process starts until inference. Add host
declarations and opt into packaged types only when the host provides them:

```csharp
var globals = new Dictionary<string, string>
{
    ["globals.d.ts"] = """declare const _: Pick<typeof import("lodash"), "orderBy">;"""
};
IJavaScriptOutputProvider checker = TypeScriptRuntime.CreateProvider(globals, "lodash");
// For standard ECMAScript alone, use TypeScriptRuntime.CreateProvider().
```

The optional library names are `lodash` and `dayjs`. Their declarations are
not runtime implementations. On explicit request, pass a snapshot and context:

```csharp
var proposal = await checker.InferAsync(document.Snapshot, context, cancellationToken);
if (proposal is { Incomplete: false })
{
    var proposed = JsonLanguage.MergeInferredSchema(existing, proposal.Schema);
    // Review the diff, recheck the revisions and apply only on confirmation.
}
```

The merge helper is in `Shin.EditorKit.Json`. It keeps existing constraints,
annotations and requiredness, including nested properties and array items.
It skips incompatible types, references and complex compositions. A partial
proposal remains partial regardless of what the current contract contains.

Alternatively, omit the runtime package and call
`new TypeScriptOutputProvider(nodePath, compilerPath)` with trusted absolute
paths to your Node executable and TypeScript's `lib/typescript.js` with its
standard libraries. Never take these paths from a document or remote project.
No PATH search, project config, extensions, download, or background daemon.
One isolated compiler invocation receives the source and selected type facts
over stdin. The compiler sees a virtual async function and standard library,
not the expected OUT. It never runs the submitted script. The child receives
no inherited environment. On Windows the provider supplies only `SystemRoot`
from the OS Windows folder so Node can initialize. A local process is
**not a security sandbox**.
Do not supply a runtime you do not trust. The input limit is 65,536 UTF-16
units and 1 MiB including context; the result is limited to 128 KiB. The child
has a ten-second deadline and is stopped on cancellation. Broken syntax or
unavailable inference may return null; do not silently substitute a different
proposal. TypeScript `any`, unknown or non-JSON shapes are not reliable types.

For source tests of this explicit-path adapter, set `EDITORKIT_TEST_NODE` and
`EDITORKIT_TEST_TYPESCRIPT` to those two absolute paths. These settings are
read by tests, not the library. The bundled verification needs neither.

When a host supplies library types, pass a dictionary of virtual names and
declaration **text** as the third constructor argument. Only relative
`.d.ts` names using forward slashes are accepted. The provider snapshots
up to 128 files within the shared 1 MiB request limit. Ambient declarations
take precedence over generic hints on the same root. For example:

```csharp
var checker = new TypeScriptOutputProvider(nodePath, compilerPath,
    new Dictionary<string, string>
    {
        ["node_modules/@types/shop/index.d.ts"] =
            "export function first<T>(rows: readonly T[]): T;",
        ["globals.d.ts"] = """declare const shop: Pick<typeof import("shop"), "first">;"""
    });
```

The compiler resolves these names only in its virtual file map. Do not
populate it from document references or untrusted project configuration.
Use curated declarations for the actual runtime API, not all available methods.

### JSON property editing

Use `JsonLanguage.TryCreate(schema)` when unsupported schema features should let
the host select a smaller explicit contract. It returns null on unsupported or
invalid schemas. `Create` still throws for those errors.

```csharp
using System.Text.Json;
using EditorKit.Json;

var initial = JsonSerializer.SerializeToElement(25);
var selection = JsonLanguage.SelectOrInsertProperty(document, "limit", initial);
if (selection is { } value) editor.Select(value.Start, value.End);
```

On the document owner's thread, this selects an existing top-level value without
changing the revision, or inserts a missing field in one undo step. The host owns
the default value and the decision to edit; the SDK owns escaping, line endings
and converting JSON offsets to UTF-16. Null means no safe selection or edit.

### On-demand database names

```csharp
using EditorKit.Sql;

var catalog = new SqlCatalog(SqlDialect.PostgreSql, [])
{
    Parameters = [new("session.region.code", "text")]
};
var language = SqlLanguage.CreateWithLookup(catalog, async (request, token) =>
{
    // Host implementation: enforce permissions, scope, deadline and result size.
    var rows = await ReadNamesAsync(request.Relation, request.Prefix, token);
    return [.. rows.Select(r => new SqlNameSuggestion(r.Label, r.QuotedName, r.Type))];
});
```

Typing stays local. Explicit completion can add a second batch from the host.
A null `Relation` requests qualified tables (for example label `app.Items`,
insertion `app."Items"`). Otherwise the relation is already quoted for the selected
dialect and the response supplies column identifiers. Never treat this as executable
SQL. The SDK validates identifier edits, keeps aliases and projections scoped and
replaces the appropriate part of the current revision. Return an empty batch when
metadata is unavailable. Cancel reads on context changes. No connection is included.
For a custom provider, the lower-level `ISqlCompletionProvider.GetLookup` on the
plain `SqlLanguage.Create(catalog)` still exposes the lookup plan without I/O.

Use `SqlIndex.FromMetadata` with the completeness flag from the catalog. Unknown
coverage is not a missing index. Use `SqlLanguage.TryParseQualifiedName` when
converting a user-entered qualified identifier to a pair of metadata keys.

## Write a provider

### Local suggestions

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

When a host validation step returns issues, keep the exact document snapshot
used for that step. Set `language = language with { AdditionalDiagnostics =
new DiagnosticIndex(snapshot, findings) }` and reassign the language to the view.
Avalonia and WPF combine that index with local and asynchronous provider
reports. An identical string in a different snapshot does not qualify.
Set the property to null when the context changes, even if the text did not.
Nonvisual consumers can use `language.IndexDiagnostics(snapshot, report.Diagnostics)`.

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
