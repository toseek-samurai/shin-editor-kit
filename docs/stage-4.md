# Language injections and advanced editing

Two optional host adapters reuse the [language SDK](stage-3.md). The editor still owns a single editable document and one undo history. An embedded provider reads only its virtual text. No JavaScript evaluation, SQL execution or database lookup is involved.

## Try the examples

- **notebook.md**: click the issue count. The schema proposes changing `"Dark"` to `"dark"`. Enter accepts, Escape dismisses. Undo in the other pane. Fold the JSON block. In the second half of the file, hover over `title` in `p.title` to see a SQL hint projected through JavaScript and Markdown.
- **catalog.js**: replace `.title` with a dot after `p`. The list contains only columns of `products`. Replace `productId` inside `${productId}` with `p`. Now the list offers the preceding JavaScript declarations. The footer shows the host and active child when analysis is available.

![A schema correction and an embedded SQL query in the same notebook](notebook-fix.png)

## Embed a host

Use the [local feed](stage-2.md#install-locally). Install only the adapters you need. These optional packages do not reference each other or Avalonia.

```xml
<PackageReference Include="Shin.EditorKit.Markdown" Version="[1.0.0-rc.5]" />
<PackageReference Include="Shin.EditorKit.JavaScript" Version="[1.0.0-rc.5]" />
<PackageReference Include="Shin.EditorKit.Json" Version="[1.0.0-rc.5]" />
```

```csharp
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Json;
using EditorKit.Markdown;

var json = JsonLanguage.Create("""{"properties":{"mode":{"enum":["dark","light"]}}}""");
var script = JavaScriptLanguage.Create("config", json);
var notebook = MarkdownLanguage.Create(("json", json), ("javascript", script));
var document = new EditorDocument("~~~javascript\nconst theme = config`{\"mode\":\"Dark\"}`;\n~~~");
var snapshot = document.Snapshot;
var result = await notebook.Analyzer!.AnalyzeAsync(snapshot, CancellationToken.None);
var issue = result.Diagnostics.Single();
// Present the correction to the user. Only after acceptance and context checks:
if (issue.Fix?.TryApply(document) == true) document.Undo();
```

In an Avalonia host set `editor.Document = document` and `editor.Language = notebook`. The view already handles caret routing, popups and acceptance. Subscribe to `AnalysisChanged` and read `Analysis?.LanguageAt(offset)` for a status bar. To inject SQL, pass your own provider to `JavaScriptLanguage.Create("sql", sql)`. See [the Playground wiring](../samples/EditorKit.Playground/Samples.cs) and the [sample catalog](../samples/EditorKit.Playground/StoreCatalog.cs). The catalog is not bundled in the JavaScript package.

## Implement a host

1. Use `CompositeLanguage.Create(parse, trigger)`. Keep `trigger` cheap; it runs during input. On a worker, parse a specific immutable host snapshot and return a `LanguageLayout` with outer decorations, regions and an optional completion source for the outer language.
2. Use `new TextProjection(snapshot, region)` for a literal slice. Its content shares the immutable text tree. Both ends are valid insertion points. Use ordered, disjoint `ProjectionChange` entries in **absolute host UTF-16 offsets** for decoded escapes or substitutions. Escape boundaries map as a whole. A hole supplies synthetic text but never accepts a write across it. A collapsed join has no unique reverse mapping.
3. Assign each child a `LanguageRegion`. Order regions by source, placing outer regions before contained ones. Siblings must not overlap; nested regions belong inside holes. Keep host tokens out of child literals. Choose the narrowest real region for completion. If a provider reports zero tokens, it does not gain ownership of another language's text.
4. Supply `Encode` when the host has special quoting rules. It must preserve concatenation so the editor can translate snippet stops. Supply `Allows` to reject delimiter changes in the **combined** host edit batch. These functions prepare data on a worker, not callbacks during acceptance.
5. Discard results on a context change. The projection translates tokens, hover spans, diagnostics, folds, completions, all editable fields, secondary edits and every alternative of a quick fix. Signature help and local definition/reference requests are routed through the same region. External targets still require host approval. Use `LanguageLayout.OuterSignatures` and `OuterNavigation` for the host. No automatic cross-language formatting, rename or forwarding to a server. A decoration can split around a hole. A diagnostic crossing a hole can appear on its first real fragment without a fix. A replacement must map in full; no partial application. An accepted fix still uses the [Core editing checks](embedding.md#offer-explicit-fixes).

A host layout and successful merged analysis are shared by views requesting the same revision and provider instance. One latest snapshot key is retained weakly. Cancelling one pane does not cache its failed analysis; another may retry. Completion needs the structural parse but does not wait for the combined diagnostics. The parser itself is synchronous on a worker. No incremental host parser is claimed.

## Supported scope

| Adapter | Contract and limits |
| --- | --- |
| Markdown | [Markdig](https://github.com/xoofx/markdig) 1.8.0 (BSD-2-Clause). Only top-level [fences](https://spec.commonmark.org/0.31.2/#fenced-code-blocks), matched by first info word, case insensitive. Indentation and interior CR/LF are verbatim; the final line break before a closer belongs to Markdown. A blank content line is editable. Adjacent fence lines without a content line have no insertion region. Unclosed fences run to EOF. No list or quote de-indentation. Up to 1,048,576 units, 50,000 lines and 64 registered blocks. |
| JavaScript | [Acornima](https://github.com/adams85/acornima) 1.9.6 (BSD-3-Clause). Module syntax and one exact, bare tag. Uses cooked values. Each interpolation contributes `?` to the virtual text, never the expression's value. Use only with a child that understands this convention. Invalid escapes have no editable child. An unfinished template can recover if appending a closing backtick yields a valid module. Other parse errors may suspend injections. Identifier completion in expressions uses earlier top-level variable declarations, not full scope or type resolution. Up to 262,144 units, 64 templates and 8,192 substitutions per template. |
| SQL | [Shin.EditorKit.Sql](stage-5.md#supply-sql-metadata) uses SqlParserCS 0.6.5 (MIT), explicit PostgreSQL or ClickHouse profiles and a host-supplied catalog. SQL inside templates has the same metadata rules as standalone SQL. No connection or execution. |
| Composition | The composite provider stops at virtual depth four. A trusted host should also bound parse work and requested edits. [Multi-caret editing](stage-2.md#multiple-selections) does not fan out language completions or quick fixes. The [LSP adapter](lsp.md) is for top-level buffers, not automatic projection of nested regions. |

## Inline diagnostics

In **palette.json**, add `"mode": "Dark",` and a second `"version": 3,` after `preview`.
The editor distinguishes a correctable enumeration error and a duplicate-property warning.
A pinned pane continues to show only its own revision's problems.

![JSON diagnostics on an edited palette alongside a pinned revision](inline-issues.png)

- Click a margin marker or its message to navigate. F8 and Shift+F8 traverse all issues, including
  multiple problems at a single offset. The status button uses the same command. Navigating reveals
  hidden code and selects a single insertion point. A suggested correction still needs Enter or a click.
- One marker per logical line identifies the highest severity, or the currently visited issue.
  The label shows how many other messages start on that line. Underlines cover the individual spans.
  A message is drawn only after the last visual row of the line, if space permits. It does not change
  wrapping, selection geometry, scrolling or copied text. Toggle inline messages per pane in the toolbar.
- The [host API](embedding.md#display-diagnostics) applies equally to projected and ordinary spans.
  A pinned pane permits navigation but never offers edits. With [multiple selections](stage-2.md#multiple-selections),
  diagnostic markers remain visible but a quick fix requires a single selection.

## Verify

[Diagnostic tests](../tests/EditorKit.Tests/DiagnosticIndexTests.cs) cover overlap, ties,
invalid spans, zero-length EOF issues and cancellation. [Native checks](../samples/EditorKit.Playground/MainWindow.DiagnosticSmoke.cs)
cover the two themes, margin and message clicks, collapsed code, a read-only peer and the acceptance
of the second of two fixes at one offset.

Run the [standard checks](../README.md#verify). [Projection tests](../tests/EditorKit.Tests/ProjectionTests.cs) cover offsets, fences, cancellation, weak retention and stale responses. [Template tests](../tests/EditorKit.Tests/TemplateTests.cs) cover interpolation isolation, nested layers, escapes and reverse edits. [Native smoke](../samples/EditorKit.Playground/MainWindow.LanguageSmoke.cs) exercises both fixtures, including the pinned comparison. [Performance](performance.md) distinguishes provider execution from display latency.
