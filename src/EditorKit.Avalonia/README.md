# Shin EditorKit: Avalonia

Add a native code editor to an Avalonia 12 desktop app on macOS, Windows or Linux. The control draws its own text, selections and popups. It needs no WebView or language server.

## Get started

For short rich messages see [MessageComposer](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/composer.md).
It uses a proportional text layout with native input and a formatting-aware undo history.
Use `CodeEditor` for source files.

Reference `Shin.EditorKit.Avalonia` in a .NET 10 project. Run this on the UI thread of an initialized Avalonia 12 application.

```csharp
using EditorKit.Avalonia;
using EditorKit.Core;

var draft = new EditorDocument("const rate = 0.25;");
var editor = new CodeEditor { Document = draft, ShowLineNumbers = true };
var original = new CodeEditor { Document = EditorDocument.ReadOnly(draft.Snapshot) };
```

Place them in separate Grid columns. Edits in the first view leave the original intact. For two live views, give both controls the same draft instead.

Start with plain text. For the example below, add matching versions of `Shin.EditorKit.JavaScript` and `Shin.EditorKit.Sql` and [connect the two languages](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/stage-4.md#embed-a-host).

![SQL column completion inside JavaScript beside a pinned revision](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/sql-columns.png)

[First view and data binding](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/embedding.md#first-view) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
