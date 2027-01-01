# Local language servers

The optional **Shin.EditorKit.Lsp** package uses [StreamJsonRpc](https://github.com/microsoft/vs-streamjsonrpc)
for a subset of [LSP 3.17](https://microsoft.github.io/language-server-protocol/specifications/lsp/3.17/specification/).
There is no bundled server, automatic discovery, download, project build or default background process.

For a source-only example with local Tree-sitter syntax, cross-file references and
an explicit auto-import review, see the [Workspace SDK and Pyright lab](../labs/EditorKit.Workspace.Lsp/README.md).
The lab adapter is not included in the published LSP package.

## Try the C++ sample

Use an installed, trusted [clangd](https://clangd.llvm.org/). On macOS with developer tools:

```sh
dotnet run --project samples/EditorKit.Playground -c Release -- --clangd /usr/bin/clangd
dotnet run --project samples/EditorKit.Playground -c Release -- --smoke --clangd /usr/bin/clangd
```

Only the two [C++ samples](../samples/EditorKit.Playground/Assets/Cpp) are registered. In **order.cpp**:

- F12 on `subtotal` requests the definition in **pricing.hpp**. The playground, not the control,
  chooses to open the target. Use Shift+F12 for references.
- F2 on `total`, enter `amount`, then Preview. Four proposed edits appear. Escape dismisses them.
  Nothing is changed. This shortcut belongs to the host, not the core.
- Type a dot after `item` or press Ctrl+Space. Try Ctrl+Shift+Space inside `subtotal(...)`.
  Try an unknown identifier, then Undo.
- Starting with RC.12, collapse the body of `quote` using the fold marker. The local
  server must advertise folding ranges. The opt-in clangd smoke checks this too.

![Preview of four suggested C++ changes](clangd-rename.png)

## Try TypeScript

Point the sample at a trusted local [typescript-language-server](https://github.com/typescript-language-server/typescript-language-server) executable. Supply its TypeScript runtime separately. The optional inference runtime is not a TypeScript language server. Use this **instead** of `--clangd`:

```sh
dotnet run --project samples/EditorKit.Playground -c Release -- --smoke --typescript /absolute/path/to/typescript-language-server
```

Omit `--smoke` for interactive use. The [two synthetic buffers](../samples/EditorKit.Playground/Assets/TypeScript) exercise typed member suggestions, signature help and imported definitions. No other buffers are registered. The child process is not a sandbox.

## Optional proposals

By default completions are plain text only. For a trusted server, construct the workspace
with `EnableEditProposals = true` before opening the session. This opts in to:

- Simple [numbered fields](https://code.visualstudio.com/docs/editing/userdefinedsnippets) in text order: `$1`, `${2:value}`, `$0`. No variables, transforms, repeated fields or choices.
- [Completion edits](https://github.com/microsoft/language-server-protocol/blob/gh-pages/_specifications/lsp/3.17/language/completion.md) such as a same-buffer import. Up to 64 disjoint secondary changes and 65,536 inserted units per batch. Acceptance and undo cover the entire proposal.
- Explicit [quick fixes](https://github.com/microsoft/language-server-protocol/blob/gh-pages/_specifications/lsp/3.17/language/codeAction.md) on Ctrl+. when no local alternative exists. Only enabled `quickfix` proposals with `edit.changes` for the exact active URI, no commands, annotations or document operations. At most six choices. The host still owns permission checks.

The [protocol tests](../tests/EditorKit.Tests/LspTests.cs) exercise these restricted shapes.
A server-specific smoke only proves the features requested in that scenario.

## Minimal nonvisual host

Reference [Shin.EditorKit.Lsp 1.0.0-rc.12](https://www.nuget.org/packages/Shin.EditorKit.Lsp/1.0.0-rc.12) from NuGet.
Here the host passes a trusted absolute executable path and an absolute workspace directory.
The document is virtual: no source file needs to be written. The sample uses clangd flags;
other servers need their own arguments.

```csharp
using EditorKit.Core;
using EditorKit.Lsp;

var buffer = new EditorDocument("int answer() { int value = 42; return value; }");
var workspace = new LspWorkspace(args[1], [new("demo.cpp", "cpp", buffer)]);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
await using var server = await LspSession.StartAsync(workspace, args[0],
    ["--enable-config=false", "--background-index=false", "--pch-storage=memory"], timeout.Token);
var language = server.GetLanguage(buffer);
var revision = buffer.Snapshot;
int offset = revision.GetText().IndexOf("value", StringComparison.Ordinal);
if (language.Rename is not { } rename) return;
var preview = await rename.PreviewRenameAsync(revision, offset, "result", timeout.Token);
if (preview?.Documents.Single().Edits.Length != 2 || buffer.Snapshot != revision)
    throw new InvalidOperationException();
```

In a UI host, keep the session alive for the workspace lifetime. Set `editor.Document = buffer` and
`editor.Language = language` on the UI thread. Detach the language before disposing. Use one
session per trusted server and workspace, not per keystroke or pane. Direct callers should run
provider work off the UI thread. The Avalonia control already does this.

## Responsibilities and limits

1. **Trust.** Only opt in for a known binary, approved arguments, allowed workspace and text.
   A child process is **not a sandbox**. It may read project files, follow links, invoke tools
   or access the network with the user's privileges. For example, [clangd uses compilation
   commands](https://clangd.llvm.org/design/compile-commands). Treat the project, parents,
   environment and configuration as trusted. Do not take executable paths or switches from a buffer.
   The launcher uses no shell, passes arguments separately and forwards only basic path, user,
   locale and temporary-directory variables. It drains stderr without logging text.
   For a separately managed process use `ConnectAsync(workspace, toServer, fromServer, token)`;
   the session owns both accepted streams. No TLS or network transport is configured here.
2. **Synchronization.** The fixed workspace holds 1-32 distinct buffers, each up to 262,144 UTF-16
   units. Only registered buffers are sent; identifiers are file URIs under the supplied root.
   The server must support UTF-16 positions, open/close and full or incremental sync. A changed
   document is sent before the next query. Starting with RC.12, incremental servers get one
   [ranged replacement](https://github.com/microsoft/language-server-protocol/blob/gh-pages/_specifications/lsp/3.17/textDocument/didChange.md)
   between the last sent snapshot and the latest revision. It never splits surrogate pairs
   or CRLF. Multiple distant edits include the unchanged gap; this is not an edit log.
   Full-sync peers still receive the complete new text.
   A pinned older revision is not sent back over a live document. Top-level buffers only:
   [embedded regions](stage-4.md) are not automatically shared with external processes.
3. **Features.** Negotiate full relative semantic tokens (up to 50,000), plain completions
   (up to 100 from the first 512; no commands; snippets and secondary edits require opt-in), signatures,
   definitions, references (first 4,096) and preview rename. The adapter also
   requests line folding from advertising peers only. It considers the first 2,048 ranges,
   drops invalid or crossing regions and keeps both boundary lines visible.
   Versioned push diagnostics
   (up to 200) replace the current report. RC.12 invalidates cached reports
   when a registered dependency changes. Ignore unversioned reports; `HasDiagnosticReport`
   distinguishes absence from a valid empty report. Boundaries apply to interpreted results,
   not raw RPC frame sizes. Only use trusted peers; bound streams upstream where necessary.
4. **Navigation.** Handle `CodeEditor.NavigationRequested` using an existing host mapping.
   Check URI, snapshot identity and permission before selecting the range. Never read arbitrary
   server paths. Local targets stay within the control. Server coverage depends on its index and
   compilation settings; a result is not proof of all usages.
5. **Rename.** [Workspace edits](https://github.com/microsoft/language-server-protocol/blob/gh-pages/_specifications/lsp/3.17/types/workspaceEdit.md)
   become immutable preview data only. The adapter accepts simple `changes` or matching numbered
   `documentChanges`, up to 4,096 non-overlapping, single-line identifier replacements using the
   requested name. Unknown documents, operations, annotations, mismatched versions, broken
   grapheme boundaries and partial conversions invalidate the entire preview. Recheck **all**
   relevant snapshots, ownership, writability and permissions after review. No automatic file
   operations, cross-document transaction or server command execution. The sample displays
   at most 100 rows and invalidates the panel when a participating document changes.
6. **Lifecycle.** Requests are serialized. Cancel obsolete requests. Check both the request identity
   and the active workspace before presenting an answer. The default deadline is eight seconds.
   An active request timeout ends the session; the editor remains usable. Watch `LanguageFailed`
   and `IsConnected`. On disconnection detach the language, dispose and explicitly start a new
   session. No silent restart. Dispose sends close, shutdown and exit when possible, then stops
   a remaining owned process. Do not log server messages, exceptions or document contents.

See the [protocol fixtures](../tests/EditorKit.Tests/LspTests.cs) and
[opt-in native smoke](../samples/EditorKit.Playground/MainWindow.ServerSmoke.cs). The ordinary
smoke does not require clangd; it does not certify another language server or operating system.
