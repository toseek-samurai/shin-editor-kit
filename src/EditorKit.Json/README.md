# Shin EditorKit: JSON

Offer property names, enum values, documentation and fixes from a local schema. No remote schema lookups or desktop toolkit required.

## Get started

Reference `Shin.EditorKit.Json` in a .NET 10 project. Use matching versions of all Shin EditorKit packages.

```csharp
using EditorKit.Core;
using EditorKit.Json;

var json = JsonLanguage.Create("""
    {"type":"object","properties":{"mode":{"enum":["dark","light"]}}}
    """);
var draft = new EditorDocument("""{"mode":"Dark"}""");
var result = await json.Analyzer!.AnalyzeAsync(draft.Snapshot, CancellationToken.None);
foreach (var issue in result.Diagnostics)
    Console.WriteLine(issue.Message);
```

In a desktop view, assign the language to `Language` (Avalonia) or `LanguageServices` (WPF). Try the proposed correction to `"dark"`. Applying a fix is an explicit, undoable edit. This provider implements a documented subset of JSON Schema.

![JSON property suggestions from the application schema](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/json-completion.png)

[Supported schema keywords and limits](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/stage-3.md#local-json-vocabulary-and-limits) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
