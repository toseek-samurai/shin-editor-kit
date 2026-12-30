# Shin EditorKit: C#

Use Roslyn for C# diagnostics, member completion, signatures and navigation in the active document. No project build or code execution required.

## Get started

Reference `Shin.EditorKit.CSharp` in a .NET 10 project. Use matching versions of all Shin EditorKit packages.

```csharp
using EditorKit.Core;
using EditorKit.CSharp;

var csharp = CSharpLanguage.Create();
var draft = new EditorDocument("class Example { int Twice(int n) => n + n; }");
var result = await csharp.Analyzer!.AnalyzeAsync(draft.Snapshot, CancellationToken.None);
Console.WriteLine(result.Diagnostics.Length);
```

The default provider uses a small local reference set. For an existing project pass a Roslyn compilation and its original syntax tree to `CSharpLanguage.Create`. The host owns project loading and must refresh the provider when references change.

![C# call with the active parameter highlighted](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/csharp-signature.png)

[Compilations, symbol scope and limits](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/stage-5.md#c-with-roslyn) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
