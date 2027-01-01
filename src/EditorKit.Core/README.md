# Shin EditorKit: Core

Build a text tool without a UI dependency. Capture an immutable revision, edit the live document, then use the original for a comparison or background analysis.

## Get started

Reference `Shin.EditorKit.Core` in a .NET 10 project. Use matching versions of all Shin EditorKit packages.

```csharp
using EditorKit.Core;

var draft = new EditorDocument("mode: dark");
var original = draft.Snapshot;
draft.Replace(new TextPoint(0, 6), draft.End, "light");

var pinned = EditorDocument.ReadOnly(original);
Console.WriteLine(pinned.GetText()); // mode: dark
Console.WriteLine(draft.GetText());  // mode: light
draft.Undo();
```

One writer owns the live document. Workers can read snapshots. Each attached view owns its selections and scroll position, while undo history belongs to the document. Both desktop controls already bring in Core.

In RC.12, providers can return `LanguageAnalysis.Notices` for a Problems panel separately from inline `Diagnostics`. Both use offsets in the analyzed snapshot, including when projected from an embedded language.

![Multi-caret selection next to a pinned snapshot](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/multi-select.png)

[Snapshots, transactions and ownership](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/stage-1.md) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
