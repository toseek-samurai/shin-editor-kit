# Incremental syntax for local buffers

This is a source-only experiment, not a NuGet package or part of EditorKit Core.
Use it for structure, colors, folds and parser diagnostics without starting a
language server. Choose a dedicated compiler or [LSP](../../docs/lsp.md) for types,
completion, cross-file definitions and rename. For lexical colors alone the
[TextMate catalog](../EditorKit.Grammars) does not require this project.

## Attach to a host

Reference [EditorKit.TreeSitter.csproj](EditorKit.TreeSitter.csproj) in a local
.NET 10 host. Use one provider per document, not per keystroke. In a long-lived
view store it on the document owner. This example has a single awaited lifetime.

```csharp
using EditorKit.Core;
using EditorKit.TreeSitter;
using EditorKit.Workspace;

var document = new EditorDocument("def price(units):\n    return units * 25\n");
using var syntax = new SyntaxDocument(document, ".py");
var text = document.Snapshot;
var report = await Task.Run(async () => await syntax.AnalyzeAsync(text, cancellationToken), cancellationToken);
if (document.Snapshot == text)
{
    var outline = DocumentOutline.Create(text, report, "Python", syntax.GetSymbols(text), cancellationToken);
    var hits = outline.Entries("catalog.py");
}
```

For Avalonia set the view's document and `new EditorLanguage(syntax)` on the UI
thread. The view runs analysis on a worker. [ProjectBar](../EditorKit.Insights)
reads the published `IDocumentSymbols` for that revision. Detach the view, cancel
work and dispose the provider at close. Dispose never waits for an in-progress
native parse; the worker releases its parser and tree on return. No source is executed.

## Scope and costs

- Fixed extensions: `.py`, `.rs`, `.go`, `.java`, `.rb`, `.cs`. Check
  `SyntaxDocument.Supports` before binding. A supported grammar does not imply
  semantic classification. The outline covers selected named declarations.
- [TreeSitter.DotNet 1.3.0](https://www.nuget.org/packages/TreeSitter.DotNet/1.3.0)
  supplies the engine and grammars. Restore caches the whole package. The project
  copies only seven native libraries for the build RID (or SDK host RID if omitted).
  Build per target. Use a matching RID from the package; never load paths from
  document data. Check native licenses, notices and each target before distribution.
- [Incremental parsing](https://tree-sitter.github.io/tree-sitter/using-parsers/3-advanced-parsing.html):
  compare immutable snapshots, edit a copy of the accepted tree, parse against it,
  then publish only for the current document. The worker still materializes the source
  string. Tree-sitter counts LF rows, the binding accepts UTF-16 columns. Cancellation
  is cooperative around the native call and during traversal.
- Projection reuses complete, error-free top-level blocks outside both the text
  replacement and structural changes. Later offsets and line numbers move with the
  text. The projection cache keeps at most 2,048 entries from one revision.
  `ReusedBlocks` describes presentation, not the native parser's internal reuse.
- Limits: 262,144 UTF-16 units, 10,000 lines, 16,384 units per line, 512 declarations,
  2,048 folds and 100 diagnostics. A size refusal is informational, not a clean result.
  One parser error may cover many recovery nodes; the editor marks its first line.
  For one missing punctuation token or a simple Python header, at most one trial parse
  is made up to 32,768 units. A fix requires a clean trial and explicit review.
  Syntax success says nothing about types, intent or runtime behavior.

See [host wiring](../EditorKit.Workbench/WorkbenchWindow.Grammars.cs),
[equivalence tests](../EditorKit.Workspace.Tests/NativeSyntaxTests.cs) and the
[load probe](../README.md#workspace-load-probe).
