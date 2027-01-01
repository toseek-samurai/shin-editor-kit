# Language servers in the Workspace SDK

Local experiment, not a NuGet package. This project references Workspace and
EditorKit.Lsp, not Avalonia, Tree-sitter, Node or a specific server. The host owns
the approved buffers, any syntax providers and one trusted session. A project can
use LSP alone or keep the local syntax pipeline for colors, folds and structure.

## Try two real Python buffers

The optional [Workbench sample](../EditorKit.Workbench/WorkbenchWindow.Python.cs)
uses Pyright over stdio. A normal run never discovers or starts an external server.
With Node and npm installed, the following commands from the repository root use
a project-local server on macOS or Linux. No global installation is required.

```sh
npm install --prefix artifacts/pyright-lab --no-save --no-package-lock --ignore-scripts --no-audit --no-fund pyright@1.1.414
dotnet run --project labs/EditorKit.Workbench -c Release -- --pyright "$PWD/artifacts/pyright-lab/node_modules/.bin/pyright-langserver"
```

Add `--smoke` after the executable path for the automated native check. Omit both
options to run without Python LSP. Use only a trusted absolute executable; do not
accept one from project data. A language server is a local process, **not a sandbox**.
The host only sends the two [example files](../EditorKit.Workbench/Assets/Python),
but a server can inspect its working directory, dependencies and local configuration.
The sample uses the copied fixture directory in the build output. Edits, including
the initial missing import, are in memory. The Python code is never executed.

1. In `checkout.py` peek at the call to `unit_price` or press F12. The declaration
   is in `pricing.py`. View references there: the import and call are separate uses.
2. Request code actions inside `volume_discount`. Pyright supplies an auto-import
   completion. Review the extra insertion into the existing import and choose Apply.
   There is no extra replacement of the already typed identifier.
3. Edit the declaration on the right. A missing export is reported in the unchanged
   consumer. Undo there, then undo the import in the consumer. Check the diagnostic
   returns for the original missing import.

## Integrate

Use a fixed set of 1-32 host-approved documents, each at most 262,144 UTF-16 units.
The example below uses a local parser for each document; omit the callback for LSP
tokens and folds alone. The host must choose the correct language ID and provider.
Only enable edit proposals where the host permits local edits.

```csharp
using EditorKit.Core;
using EditorKit.Lsp;
using EditorKit.TreeSitter;
using EditorKit.Workspace.Lsp;

var source = new EditorDocument(sourceText);
var rules = new EditorDocument(rulesText);
var files = new LspWorkspace(root, [
    new("checkout.py", "python", source),
    new("pricing.py", "python", rules)
]) { EnableEditProposals = true };

await using var session = await LspSession.StartAsync(files, trustedServer, ["--stdio"], token);
using var mainSyntax = new SyntaxDocument(source, ".py");
using var rulesSyntax = new SyntaxDocument(rules, ".py");
using var project = new LspProject(session, file =>
    file.Document == source ? mainSyntax : rulesSyntax);
var active = project.Documents.Single(doc => doc.Buffer == source);
var request = active.Capture();
if (request.Language.Navigation is not { } navigation) return;
var target = await navigation.GetTargetsAsync(
    request.Snapshot, offset, SymbolQuery.Definition, request.Token);
if (request.IsCurrent(active) && target?.ExternalDefinition is { } other &&
    project.IsCurrent(other))
{
    var existing = project.Find(other.Uri);
    // Check host access again and reveal other.Span in this existing buffer.
}
```

Check for an advertised navigation provider before offering the command. Use one
owner thread. Bind each editor to its WorkspaceDocument and replace its language
on `LanguageChanged`. Keep the objects alive for the view lifetime. At close detach
views, dispose the project and local analyzers, then await session disposal.
Recreate the project and session to change the allowed set or reconnect.

## Freshness and edit policy

- The server only sees registered file URIs. A target outside the set is ignored,
  never opened from disk. Peek and reference search ask only for the target kind
  they need. Search across declarations is bounded to 2,048 entries already
  available from local analyzers, not a disk index or a complete call graph.
- On change, peer bindings are refreshed conservatively: there is no proven
  dependency graph from the server. Superseded requests and reviews are stale.
  Local syntax never waits behind a pending server request. A 45 ms debounce
  coalesces idle changes. Explicit requests synchronize immediately. The
  `Synchronization` task is for transport completion, not proof of diagnostics.
- Only versioned diagnostic pushes can augment the current local report. Old
  reports expire on a workspace edit. A clean local parse does not mean the
  server has reported. For a checked result require a non-default array from
  `IVersionedDiagnostics.GetDiagnostics` on the exact snapshot.
- Import actions are derived only from server completions that preserve the
  exact typed name and range, with additional non-empty insertions before it.
  This is a restricted subset of [LSP completion edits](https://github.com/microsoft/language-server-protocol/blob/gh-pages/_specifications/lsp/3.17/language/completion.md).
  No import path is guessed. Commands, unresolved lazy edits and external file
  edits are not executed. Different sources remain separate choices.
- For manual hosts always recheck the capture, active language, connection and
  write permissions before applying a local proposal. ProjectBar checks the
  language and revision. For multi-file renames use `project.IsCurrent` and
  `project.TryApplyRename` on the original reviewed proposal. A stale document,
  read-only participant or unsupported server response invalidates the batch.
  In particular, an unversioned `documentChanges` proposal from Pyright with
  `version: null` is not a verified rename. Do not substitute the current version.

See [session limits](../../docs/lsp.md), [ProjectBar](../README.md#project-navigation)
and the [in-memory protocol tests](../EditorKit.Workspace.Tests/LspProjectTests.cs).
