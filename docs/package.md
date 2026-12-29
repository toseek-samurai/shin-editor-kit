# EditorKit for .NET 10

For app-local inference, add the **matching version** of the optional
`EditorKit.TypeScript.Runtime` package alongside `EditorKit.JavaScript`.
Call `TypeScriptRuntime.CreateProvider()` once off the UI thread. This ships
Node and TypeScript next to the executable for osx-arm64, win-x64 or
linux-x64. No installer or package manager runs in the application.
Keep the complete `EditorKit-TypeScript` directory and notices when deploying.
Redistributed files retain their upstream licenses.

An embeddable editor for .NET desktop applications. Share one document between views
without sharing their selections, scrolling or zoom. This is a release candidate.
Pin packages to the same exact version and rebuild your host when upgrading from beta.

| Package | What it provides |
| --- | --- |
| EditorKit.Core | Snapshots, transactions, editing sessions, search and language contracts, with no UI dependency |
| EditorKit.Avalonia | Native Avalonia 12 control for macOS, Linux and Windows |
| EditorKit.Wpf | Native WPF control for Windows, independent of Avalonia |
| EditorKit.Json | Local schema hints and diagnostics |
| EditorKit.JavaScript | Host-defined async function bodies and embedded languages in tagged templates |
| EditorKit.Markdown | Embedded languages in fenced blocks |
| EditorKit.CSharp | Local Roslyn services |
| EditorKit.Sql | PostgreSQL and ClickHouse catalogs, offline validation and host-supplied estimated PostgreSQL plans |
| EditorKit.Lsp | Opt-in sessions with a trusted external language server |

Use the same version for the controls and optional providers. Each brings in EditorKit.Core
transitively. Start with just Core for nonvisual use:

```csharp
using EditorKit.Core;

var document = new EditorDocument("name");
var before = document.Snapshot;
document.Replace(new TextPoint(0, 0), document.End, "title");
var comparison = EditorDocument.ReadOnly(before);
```

See the [embedding guide](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/embedding.md)
for threading, snapshot ownership and host-supplied providers.

## WPF

Target `net10.0-windows` with `UseWPF` enabled. No Avalonia startup is required.
Bind an `EditorDocument` and an optional `EditorLanguage` from the data context:

```xml
<kit:CodeEditor xmlns:kit="clr-namespace:EditorKit.Wpf;assembly=EditorKit.Wpf"
                Document="{Binding Buffer}" LanguageServices="{Binding Services}"
                FontSize="15" WrapLines="True" />
```

WPF uses `LanguageServices`; Avalonia uses `Language`. In a Windows Forms application,
use ElementHost for WPF or WinFormsAvaloniaControlHost for the Avalonia view.
The WPF view binds its editing session on Loaded and releases it on Unloaded.
Set an accessible name. The WPF automation peer implements Value and Text; the Avalonia
peer implements Value. Both views expose `IsComposing` for host shortcut coordination.
Tentative IME text does not enter the shared document.

## Avalonia

Create this window on the UI thread after initializing Avalonia 12.1.4 with a theme.
Assign it to your desktop application's main window. Remove the Json import and Language assignment for plain text.

```csharp
using Avalonia.Controls;
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Json;

public sealed class EditorWindow : Window
{
    public EditorDocument Source { get; } = new("""{"mode":"dark"}""");
    public CodeEditor Editor { get; }

    public EditorWindow()
    {
        Editor = new CodeEditor
        {
            Document = Source,
            Language = JsonLanguage.Create("""
                {"type":"object","properties":{"mode":{"enum":["dark","light"]}}}
                """),
            TabSize = 2
        };
        Content = Editor;
        Opened += (_, _) =>
        {
            // For this tiny sample only. Search large snapshots on a worker.
            var hits = SearchResults.Find(Source.Snapshot, "dark");
            Editor.Matches = hits;
            if (hits.Count > 0) Editor.SelectMatch(0);
        };
    }
}
```

## Avalonia host contract

- Wait for attachment before assigning search highlights or selecting text. Share the document between views or use `EditorDocument.ReadOnly(Source.Snapshot)` for a pinned revision.
- Keep writes on the UI thread. Capture immutable snapshots for background work. Validate request, context, view and snapshot before displaying results. The host handles storage, encoding, permissions and persistence.
- Use `new EditorLanguage(Analyzer: analyzer, Completion: provider)` for custom capabilities. Either provider is optional. No process-wide registration. Replace the instance on a context change. Report provider failures through `LanguageFailed`; avoid logging source text.
- Set `Editor.ShowInlineDiagnostics` per pane. F8 and Shift+F8 navigate issues; `Editor.GoToNextDiagnostic()` is the same forward command. The host can read `Editor.DiagnosticAtCaret` and `Editor.HighestDiagnosticSeverity` without rescanning the list. Pinned views never offer fixes.
- Both adapters expose `Keymap`, `TryExecute`, `Palette`, `GutterMarker`, `SelectRectangle` and opt-in `AutoPairBrackets`. Shift+Alt+F requests formatting when supported. `CompletionSources` combines up to eight ordered providers; Tab and Shift+Tab move between template fields.
- Use Ctrl+Space for suggestions, F1 for documentation, Ctrl+. for a proposed fix, Enter to accept and Escape to cancel. A correction is explicit and undoable.
- JSON supports a local subset: single type, properties, required, boolean additionalProperties, one items schema, enum or const, string/array length limits, default, description and nonrecursive named references in root $defs or definitions. Unsupported constraints are rejected. URLs and references are never fetched. Beyond 1,048,576 UTF-16 units or 131,072 tokens, analysis reports a limit and completion stops. This is not full JSON Schema validation.

## Multiple carets

After attachment use `Editor.SetSelections([new EditorSelection(new TextPoint(0, 1)), new EditorSelection(new TextPoint(0, 7))], primaryIndex: 1)`.
Typing edits both positions as one transaction. `Editor.Selections` is ordered by document position, while
`Editor.SelectedText` describes only the primary range. Call `Editor.ClearSecondarySelections()` before
offering a completion or quick fix. To convert existing search results call `Editor.SelectAllMatches()`.
The limit is 10,000 ranges per view. For larger replacements use `SearchResults.ReplaceAll` after checking `FitsHistory`.

## Optional language services

Reference EditorKit.CSharp to use `EditorKit.CSharp.CSharpLanguage.Create()` with a local reference set,
or pass a Roslyn compilation and the original syntax tree. F12 selects a definition in this file;
Shift+F12 cycles through references. Ctrl+Shift+Space requests signature help.

Reference EditorKit.Sql for PostgreSQL or ClickHouse completion and offline diagnostics.
The host owns metadata discovery and access controls. Replace the language on context changes.
Use immutable catalog names and types only, never parameter values or credentials.

```csharp
using EditorKit.Sql;

var products = new SqlTable("products", [new("id", "bigint"), new("title", "text")])
{
    Indexes = [new("pk", ["id"], IsUnique: true)]
};
var sql = SqlLanguage.Create(new SqlCatalog(SqlDialect.PostgreSql, [products]),
    new ExplicitColumnsValidator());
// Assign sql to the attached control's Language property.
```

Null index metadata is unknown. An empty array means known to have no indexes.
PostgreSQL index advice is heuristic and does not predict a query plan.
Add trusted offline rules via ISqlValidator. This package does not execute SQL.

For an incomplete catalog use `SqlLanguage.CreateWithLookup`. Only explicit
completion requests additional identifiers from the host. The editor never sends
the document to the lookup callback. Supply dotted bindings as ordinary parameters.
Use `JavaScriptLanguage.CreateFunctionBody` with a `JavaScriptContext` to describe
globals, functions, arguments and results in async scripts. Set an optional
`JavaScriptContext.OutputSchema` for local return warnings. Use
`IJavaScriptAnalyzer.InferOutput` off the UI thread for a proposal. Inspect
`Incomplete`, `Gaps` and `CallPaths` before use. Inference does not replace validation. See
[host context examples](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/embedding.md#use-a-host-context).

Pass `PostgresPlan.Parse(snapshot, catalog, estimatedJson)` as an additional validator to
`SqlLanguage.Create`. Supply only a PostgreSQL estimated JSON plan obtained by your application,
and check the snapshot and catalog identities again before display. No database client is included.

For an external server, reference EditorKit.Lsp and opt in with `LspSession.StartAsync` or
`LspSession.ConnectAsync`. Consult the [LSP host contract](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/lsp.md)
before sharing any text. Server binaries, file access and applying proposed edits belong to the host.

Use `JsonLanguage.SelectOrInsertProperty(document, name, initialValue)` on the
document owner's thread. Pass a JsonElement seed. The result selects an existing
root property or the newly inserted value without reformatting other properties.
Invalid or duplicate input is not modified. See the
[JSON example](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/embedding.md#json-property-editing).

## Optional embeddings

Reference EditorKit.Markdown for top-level fenced blocks or EditorKit.JavaScript for a named JavaScript tag. Supply the child provider explicitly. Neither package includes a SQL engine, a language server or a browser. Interpolations appear as `?` placeholders in the child text. Do not use interpolations with a provider that cannot interpret those placeholders.

```csharp
var json = EditorKit.Json.JsonLanguage.Create();
var script = EditorKit.JavaScript.JavaScriptLanguage.Create("config", json);
var notebook = EditorKit.Markdown.MarkdownLanguage.Create(("json", json), ("javascript", script));
// Assign notebook to CodeEditor.Language. For a standalone .js file, assign script.
```

For a custom host, return a `LanguageLayout` from `CompositeLanguage.Create`. Only unambiguous edits inside real text are accepted by the built-in projections. Check `LanguageAnalysis.LanguageAt(offset)` for the active embedded language.
