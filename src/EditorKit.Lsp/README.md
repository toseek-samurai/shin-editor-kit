# Shin EditorKit: Language Server Protocol

Connect documents to a trusted local language server over stdio. The host chooses the executable, workspace, files and lifetime. No server binary is bundled.

## Get started

Reference `Shin.EditorKit.Lsp` in a .NET 10 project. Use a console host with two arguments: absolute paths to clangd and a workspace, in that order.

```csharp
using EditorKit.Core;
using EditorKit.Lsp;

var draft = new EditorDocument("int answer() { return 42; }");
var workspace = new LspWorkspace(args[1], [new("demo.cpp", "cpp", draft)]);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
await using var server = await LspSession.StartAsync(workspace, args[0],
    ["--enable-config=false", "--background-index=false", "--pch-storage=memory"], timeout.Token);
var language = server.GetLanguage(draft);
```

Keep the session alive while views use the language. Enabling a server shares document text with that process. Proposed workspace edits remain under host control.

RC.12 requests fold ranges when the server advertises support and sends incremental changes to incremental-sync servers. A change to another registered document invalidates cached diagnostics.

![Preview of a rename proposed by clangd](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/clangd-rename.png)

[Server trust, supported features and rename previews](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/lsp.md) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
