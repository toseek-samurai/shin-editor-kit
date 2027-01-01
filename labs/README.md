# Workspace lab

This is an **experimental consumer of the current working tree**.
The labs reference the managed libraries in `src/` directly. Only the optional
TypeScript runtime comes from the published RC.11 packages. The labs are
outside the release matrix. For a local host reference
`labs/EditorKit.Workspace/EditorKit.Workspace.csproj` alongside the matching
projects in `src/`. Do not mix two builds of the same managed assembly.
The APIs below can change. Use a .NET 10 SDK on a [supported TypeScript host](../docs/packaging.md#optional-typescript-runtime).

```sh
dotnet build labs/EditorKit.Labs.slnx -c Release
dotnet test --solution labs/EditorKit.Labs.slnx -c Release
dotnet run --project labs/EditorKit.Workbench -c Release
dotnet run --project labs/EditorKit.Workbench -c Release -- --smoke
```

The last command opens a native window, checks the scenarios below, saves renders
under `artifacts/workbench` and exits. The fixtures never execute the edited code,
open a database or follow links.

## Try it

- **Web project**: F12 on the class name `product` opens its definition in the other pane.
  Rename the CSS selector to `.card` manually, then request completion inside the HTML
  class attribute. Undo in CSS and request it again. In the script block try column
  completion after `p.` and inspect the JS interpolation inside the SQL template.
- **Type contract**: change both occurrences of `name` in the JSON schema to `note`.
  The unchanged TypeScript pane reports the removed property. Undo to recover. The
  example intentionally uses a closed object schema. Incomplete JSON detaches the
  checker; this is not JSON Schema validation or a general TypeScript project.
- **Grammars**: on the left, compare [Tree-sitter](EditorKit.TreeSitter/README.md)
  and TextMate on the same Python, Rust, Go, Java, Ruby or C# buffer. Open Structure,
  jump to `featured`, remove the final colon, review the action and undo. Changing
  engines keeps the document and its history. Lua, C++ and TypeScript samples here
  use TextMate only, as does the YAML pane. Use **TS project** for compiler services.
- **TS project**: F12 on `price.amount` in the invoice moves to the exported member in
  the right-hand file. Change the member and return value there to `subtotal`. The left
  pane reports TS2339 without editing the invoice. Undo and check completion again.
- **Python** (opt in with [`--pyright`](EditorKit.Workspace.Lsp/README.md)): inspect
  a definition in a second buffer, find references, review an auto-import and
  change an export without touching its consumer. This lab combines a trusted
  LSP session and local syntax. The default Workbench does not start a server.

## Project navigation

Use the opt-in [Files lab](EditorKit.Files/README.md) to index a local source
directory, search open drafts and unopened files, reconcile external edits and
review file moves. File operations are independent of server-backed navigation.

The optional [Insights](EditorKit.Insights/ProjectBar.axaml.cs) Avalonia project
adds the native `ProjectBar`. Place it above the editor in the same grid with
a 29 DIP top margin on the editor. Call `Connect(editor, session)` after binding
a document, and detach with `Connect(null, null)`. Route the host's tunnel
key events through `HandleKey` only when the editor surface is active and no
modal UI owns keyboard input. Do not intercept composition or OS word movement.

- Reuse a scope instance within a single authorized catalog. Replacing it clears
  the 32-entry position history. Keys are host identities, never display names
  or file paths to follow automatically. `Read` supplies visible project entries
  or graph paths. `Open` must recheck identity, access and the expected snapshot
  and bind the chosen document before returning true. Catalog hits need no text.
- Cmd/Ctrl+T filters by name, path or subsequence. Shift+F12 lists semantic
  references. Alt+F12 peeks at the declaration; Enter opens the selection and
  Escape closes it. Use Cmd+[ or Cmd+] on macOS and Alt+Left/Right elsewhere.
  Counts are direct edges. The dependency results can also include indirect paths.
- In the TS project, symbols come from compiler navigation trees for registered
  virtual sources only (up to 4096 declarations per revision). Function bodies
  contribute up to 512 local declarations and never expose wrapper offsets.
  Web selectors use the host's scoped symbol index. F2 previews a rename.
  The [edit policy](#review-and-apply) determines whether Apply is available.
- `TypeHints` is also usable independently. It asks for inferred variable and
  return types and literal parameter names after analysis settles. The optional
  projection skips sources over 64,000 UTF-16 units, caps output at 256 hints
  and six per line, and drops rows that do not fit the viewport. It does not
  insert characters into the document, selection, clipboard or undo history.
  Attach once per view, dispose on detach, and do not add a second instance
  when using ProjectBar. The internal rendering hooks are local experiments,
  not published component APIs.

## Review and apply

The bar defaults to navigation only. A host can opt into local edits by
setting `ProjectSession.CanEdit` to a live, inexpensive permission check.
The host must exclude stale, suspended and managed views. Returning true is
not permission to write to disk or call a server. Bind the project-specific
validator and commit function together for multi-file rename:

```csharp
var session = new ProjectSession(project, file.Uri.AbsoluteUri, name, "TypeScript project",
    read, open, IsCurrent: project.IsCurrent)
{
    LanguageId = "typescript",
    CanEdit = () => active && editable,
    ApplyRename = project.TryApplyRename
};
bar.Connect(editor, session);
```

For the web index use `IsCurrent: workspace.Symbols.IsCurrent` and
`ApplyRename = preview => workspace.TryApplyRename(preview)`. With no commit
callback a project rename stays preview-only. For a TypeScript function body
the bound provider targets just that buffer. It rejects generated declarations,
contract properties and unsafe names. The collision check is conservative; a
matching identifier in an unrelated scope can also prevent a proposal.

Use F2 for rename and Alt+Enter for Code Actions. Open only navigates.
Apply or Cmd/Ctrl+Enter accepts the inspected changes. Esc abandons a plan.
The editor does not run the edited code, save documents or send a request.
Preview includes all rename locations, even beyond the ordinary search page.

The [workspace](EditorKit.Workspace/EditorWorkspace.cs) preflights every
snapshot, read-only flag, edit boundary and overlap before modifying buffers.
One writer thread owns the batch. Up to 128 documents, 8192 edits and
2 Mi UTF-16 units of history payload are accepted; providers can impose lower
limits. All revised buffers become visible before the first Changed notification.
This is not a cross-thread snapshot transaction. A throwing observer is reported
after the remaining notifications; the transaction has already committed.

Undo or Redo in any participating buffer replays the whole group. A newer
local edit must be undone first. If a participant was closed, its history
evicted, or its Redo branch replaced, the remaining views cannot replay that
group. The history barrier prevents a partial replay and does not keep a closed
peer alive. The host must explicitly reopen a clean baseline to discard a barrier.

### Extending actions

Implement `ICodeActionProvider` with data-only `QuickFix` edits relative to
the supplied snapshot. Register it on `EditorLanguage.CodeActions` or use
`new CodeActionSources(first, second)` for ordered composition. The review
menu merges diagnostic alternatives, rejects stale or invalid edits and keeps
up to twelve distinct proposals. Providers should honor cancellation. No
provider callback executes during Apply.

The TypeScript adapter offers compiler-supported extraction and spelling
corrections within the current virtual source. The SQL adapter changes keyword
case at the caret or within a selection, not quoted identifiers, comments or
string contents. Composite languages translate child changes back through each
projection, including escape encoding and delimiter checks. A selection crossing
an interpolation cannot be treated as one contiguous child edit.

## Structure and diagnostics

Set `ProjectSession.LanguageId` (for example `"SQL"`, `"HTML"`, `"JavaScript"`
or `"JSON"`). Supply a `Files` callback to enumerate only documents and existing
reports the user may read in the current scope. With no callback only the active
document contributes diagnostics. Return immutable snapshots and report ranges
in the **original** UTF-16 text, or null for an unlocated issue. Refresh the bar
with `RefreshProblems()` when the host's reports or authorized files change.
Do not run a compiler or access a remote service in the callback.

- Cmd/Ctrl+Shift+O opens Structure. Select a declaration to jump to its name.
  A breadcrumb uses the enclosing extent instead; clicking it preserves the
  previous position. Scope lookup uses a sorted index, not a parser per movement.
  Outline generation runs after a 160 ms quiet period with cancellation and a
  512-entry limit. The fallback uses existing classifications and folds for
  SQL clauses, JSON properties, script declarations, HTML and CSS. It does not
  infer a complete AST. To build a custom outline pass host-mapped
  `DocumentSymbol` declarations to `DocumentOutline.Create`.
- F1 requests Quick documentation. The TS worker resolves the selected position
  even when it lies outside the cached hover budget. Other providers reuse token
  documentation and diagnostics. The view displays plain text only.
- Cmd/Ctrl+Shift+M lists known Problems. The local cache keeps up to 512 entries
  per reported revision, using weak snapshot and language identities, without
  fixes or undo stacks. The combined list is capped at 2048. A scope switch
  discards previous reports. The list is not a request to check unloaded files.

The HTML adapter accepts an optional `eventHandlers` language for quoted event
attributes and a `scriptTypes` map for custom script MIME types. The host selects
the language and declarations explicitly. Standard JS and JSON mappings take
precedence, and unknown types stay inert. For example:

```csharp
var events = JavaScriptLanguage.CreateFunctionBody(new([new("event.type", "string")]));
var web = new WebLanguages(JavaScriptLanguage.Create("sql", sql), eventHandlers: events,
    scriptTypes: new Dictionary<string, (string, EditorLanguage)>
    {
        ["application/x-settings"] = ("json", JsonLanguage.Create())
    });
```

The workbench smoke follows HTML through JavaScript into SQL, back into a
template interpolation and across a TypeScript import. It also checks that
opening a dependent diagnostic selects the correct file and Undo clears it.

## Multi-file TypeScript

[TypeScriptProject](EditorKit.TypeScriptProjects/TypeScriptProject.cs) owns one private
virtual file set and worker. Reference the lab project and matching
`Shin.EditorKit.TypeScript.Runtime` in the host. Keep one instance per project and
permission scope; open, edit, bind and close documents on the owner thread.

```csharp
using var project = new TypeScriptProject();
var data = project.Open("lib/data.ts", new("export const count = 42;"));
var page = project.Open("page.ts", new("import { count } from './lib/data'; export const n = count;"));
var links = await project.DependenciesAsync(cancellationToken);
if (links != null && links == project.Dependencies)
{
    var uses = links.Graph[page.Uri];
    var callers = links.Graph.Traverse(data.Uri, reverse: true);
    var path = callers.PathTo(page.Uri); // page.ts -> lib/data.ts
}
```

Attach `page.Buffer` and `page.Language` to the editor. Subscribe to `LanguageChanged`
for context changes; a dependency edit can affect diagnostics without changing
the document snapshot. Unsubscribe on close. Use `IsCurrent` on external targets and
rename previews before displaying them. Rename never writes files. The host must
check editability, collisions and permissions before applying any preview.

Resolution runs only against explicit virtual files. To supply mappings pass
`new TypeScriptSettings(configFiles)` to `TypeScriptProject`, where configFiles
maps virtual project-relative names to text. Supply one root tsconfig.json and
any local tsconfig.*.json bases. Check `IsReadyAsync` before replacing a syntax
provider and recreate the project when settings change. Only paths and local
baseUrl mappings affect the SDK options. No automatic disk discovery, package
installation, compiler plugins, project code execution or emit. Relative imports,
type-only imports, re-exports, directory indexes and JS-to-TS extension substitution
use TypeScript module resolution. An unresolved import has a null target. A null
graph means analysis is unavailable or stale, not an empty project. Traversals use
shortest paths; check `IsCyclic` separately for a return to the start node.

TypeScript 7 runs diagnostics. The bundled TypeScript language service supplies
editor operations and source import locations. The project lab shares the SDK worker
transport from source, not the single-body service protocol. One revision is sent
per change or worker restart. Limits: 64 virtual files, 160,000 UTF-16 units total,
2,048 import records and 1 MiB per frame. Unsupported ambient declarations and
non-literal dynamic dependencies are not a complete execution graph. No automatic
multi-file mode is added to a host that only accepts function bodies.

### File-backed projects

Use the file catalog for a mixed JS/TS source tree, including JSX and TSX:

```csharp
using var files = new FileProject(absoluteFolder);
await files.RefreshAsync(token);
var caller = await files.OpenAsync("src/view.tsx", token);
using var model = await TypeScriptProject.LoadAsync(files, caller.Path, token);
var doc = model.Open(caller.Path, caller.Editor);
var answer = await doc.Language.Navigation!.GetTargetsAsync(
    caller.Editor.Snapshot, offset, SymbolQuery.Definition, token);
if (answer?.ExternalDefinition is { } location && model.IsCurrent(location))
{
    var target = await model.RevealAsync(files, location.Uri, location.Snapshot, token);
    var binding = model.Find(location.Uri) ?? model.Open(target.Path, target.Editor);
}
```

The host owns files and binds each open buffer in the selected scope. Rebuild
the model when the catalog or settings change, on a switch to another scope,
or when discarding an edited buffer. Check `Contains` before binding. Calling
`Close` on a saved member releases its live binding but retains the source in
the catalog. Do not reuse a model with a different FileProject. A stale
definition is a reason to refresh, never to overwrite the file.

The nearest indexed tsconfig.json selects a scope. Local extends, paths,
baseUrl and selected strictness flags are supported, not package installation,
project references, plugin discovery or build output. Only local declarations
and verified SDK libraries are available. Review `LanguageAnalysis.Notices`
alongside inline diagnostics; ProjectDiagnostics includes both. Incomplete
external typing can still affect diagnostics.

The file model caps a scope at 1,024 scripts, 5 million UTF-16 units total,
160,000 per source, and 512 characters per relative path. The [import read
limits](EditorKit.Files/README.md#optional-jsts-import-planning) also apply.
One lease stages bounded frames and acknowledges a whole revision. Later
edits send changed sources. The compiler follows imports from the active file;
the language service expands to the scope for references and global queries.
The load fixture measures cold startup and 100 dependent checks on 640 files.

## Host contract

[EditorWorkspace](EditorKit.Workspace/EditorWorkspace.cs) is a single-writer registry of
explicit documents, keyed by absolute URI. Use a separate workspace per trust boundary.
An address can be virtual and does not grant access to files. Opening, editing, publishing,
accepting worker results and closing belong on the owner thread. Do not publish facts
recursively from binding callbacks. Dispose the workspace when the scope ends. External
services such as the TypeScript compiler remain the host's responsibility.

```csharp
using EditorKit.Core;
using EditorKit.Json;
using EditorKit.Workspace;

using var workspace = new EditorWorkspace();
var contract = new ContextKey<string>("order.schema");
var doc = workspace.Open(new Uri("draft://orders/request.json"), new EditorDocument("{}"),
    facts => JsonLanguage.Create(facts.Get(contract)));
var request = doc.Capture();
workspace.Publish(contract, """{"type":"object","required":["sku"]}""");
Console.WriteLine(request.IsCurrent(doc)); // False, even though the text is unchanged.
```

Read dependencies via `BindingContext.Get` synchronously in the factory. Use immutable
values with meaningful equality. Publish only authorized exports, not raw source changes.
Missing keys are tracked. Rebinding changes the set of subscribed keys. The host decides
whether a draft or a published export is authoritative and withdraws it with
`Publish(key, null)` when appropriate. This is direct dependency tracking, not automatic
module resolution or evaluation of cyclic graphs.

Bind the initial `Language` and subscribe to `LanguageChanged` without replacing the buffer.
For background work, pass the captured token and snapshot and check `IsCurrent` before
display or mutation. The view's own analysis worker already handles language changes.
See [the native host](EditorKit.Workbench/WorkbenchWindow.axaml.cs).

## Navigation and changes

[SymbolIndex](EditorKit.Workspace/SymbolIndex.cs) holds only explicitly indexed, open
documents. Use `Attach` to compose project navigation with a provider, then `TryIndex`
on the owner thread to supply a snapshot-bound set of classified ranges. Text or context
changes discard that document's entry. The host must reindex it. Queries use an immutable
view of the entries. Resolve a target only after checking `workspace.IsCurrent(location)`.

Use `language.Rename.PreviewRenameAsync` to prepare a proposal, then follow
[Review and apply](#review-and-apply). An ambiguous declaration, collision,
pending attached index or read-only participant prevents a proposal. Check
permissions and completeness for the scope the host intends to edit.

## Workspace load probe

```sh
dotnet run --project labs/EditorKit.Workspace.Load -c Release
```

The offline fixture first compares fresh Python parses with 96 single-character
edits across 1,000 functions. It verifies the final tokens, folds and bounded
outline against a fresh tree. The full run includes parser construction; the
incremental run includes the edit and projection. It then indexes 2048 buffers
containing 131072 declarations.
It measures ranked lookup, a broad prefix, references and 64-file grouped
history, rejects stale reindexing and checks weak references after close.
A separate 64-file TS project exercises graph invalidation and oversized
rename refusal. Timings are process-local observations, not service-level
guarantees. Allocations are on the measuring managed thread; retained heap
is not total RSS or Node memory. Use the same host and configuration to compare.

## Providers and limits

- [Web](EditorKit.Web) uses HtmlAgilityPack for source coordinates and Acornima for direct
  literal JS selectors. It binds style blocks, quoted style attributes, classic/module scripts
  and JSON script data. It skips unsupported script types. CSS is a small lexer and common
  property list, not a complete selector parser. Class and ID matching is conservative in
  scope but heuristic: no browser DOM, imported resource graph, cascade or JS binding proof.
  Dynamic selectors, escaping, inline event handlers and full HTML recovery are not supported.
- [Tree-sitter](EditorKit.TreeSitter/README.md) is a separate opt-in project for
  incremental syntax, declarations, folding and local punctuation proposals. Neither
  Workspace nor Insights depends on native grammars. This is not a type checker.
- [Grammars](EditorKit.Grammars) uses [TextMateSharp](https://github.com/danipen/TextMateSharp)
  on demand, separately from native language services. A cold scope initializes
  its root rules on an empty line and Python parameter rules on a fixed signature before
  timing document text. Rule state is local to a revision;
  edits re-tokenize the bounded document. Limits: 262,144 UTF-16 units, 10,000 lines,
  16,384 units per line and cooperative checks at 150 ms per line and 750 ms
  per document. No claim of semantic support.
  Review bundled grammars, native dependencies, notices and target RIDs before distribution.
- [LanguageRegistry](EditorKit.Workspace/LanguageRegistry.cs) selects explicit IDs before file
  extensions. Register host-selected factories only. For external services keep using the
  [LSP adapter](../docs/lsp.md) and its explicit workspace boundaries. The optional
  [LspProject](EditorKit.Workspace.Lsp/README.md) binds a fixed session to the Workspace SDK.
  Embedded buffers
  are not sent to a language server automatically.
