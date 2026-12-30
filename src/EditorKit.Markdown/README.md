# Shin EditorKit: Markdown

Use the right language inside each fenced block while keeping a single Markdown document and undo history. Register only the providers your application needs.

## Get started

Reference `Shin.EditorKit.Markdown` and `Shin.EditorKit.Json` in a .NET 10 project. Use matching versions of all Shin EditorKit packages.

```csharp
using EditorKit.Core;
using EditorKit.Json;
using EditorKit.Markdown;

var json = JsonLanguage.Create("""{"properties":{"mode":{"enum":["dark","light"]}}}""");
var markdown = MarkdownLanguage.Create(("json", json));
var draft = new EditorDocument("~~~json\n{\"mode\":\"Dark\"}\n~~~");
var result = await markdown.Analyzer!.AnalyzeAsync(draft.Snapshot, CancellationToken.None);
foreach (var issue in result.Diagnostics)
    Console.WriteLine(issue.Message);
```

Diagnostics map back to the original Markdown coordinates. The adapter handles top-level fences; it does not render HTML or load remote content.

![Fixing a JSON value inside a Markdown fence](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/notebook-fix.png)

[Fences, nested templates and projections](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/stage-4.md) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
