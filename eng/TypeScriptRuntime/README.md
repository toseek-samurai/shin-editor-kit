# Shin EditorKit: TypeScript Runtime

Ship the optional Node.js and TypeScript compiler with a .NET 10 executable. Use it for
explicit JavaScript return type inference or a reusable TypeScriptLanguageService.
The RC.10 runtime uses native TypeScript 7.1.2 for diagnostics and 5.9.3 for editor services and inference.
This package contains runtime assets. The providers live in Shin.EditorKit.JavaScript.

## Get started

Reference `Shin.EditorKit.TypeScript.Runtime` and `Shin.EditorKit.JavaScript` in a .NET 10 project. Build an executable for `osx-arm64`, `linux-x64` or `win-x64`.

```csharp
using EditorKit.JavaScript;

var checker = await Task.Run(() => TypeScriptRuntime.CreateProvider());
var context = new JavaScriptContext([new("request.id", "number") { Required = true }]);
var draft = new EditorKit.Core.EditorDocument("return { id: request.id };");
var proposal = await checker.InferAsync(draft.Snapshot, context, CancellationToken.None);
if (proposal is { Incomplete: false })
    Console.WriteLine(proposal.Schema.GetProperty("properties").GetProperty("id").GetProperty("type"));
else
    Console.WriteLine("No complete type available.");
```

The result is `number`: the host declares `request.id` as required. Mark a member as required only when your application guarantees it.

Keep the entire `EditorKit-TypeScript` directory beside the executable, including licenses and notices.

Create the provider once off the UI thread. The factory checks the payload; explicit inference starts the checker. Recheck the snapshot, context and proposed shape before accepting any result. The runtime does not install tools system-wide.

[Supported platforms and deployment](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/packaging.md#optional-typescript-runtime) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
