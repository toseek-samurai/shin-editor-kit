# Shin EditorKit: JavaScript

Give script authors completion for the objects your application exposes. Analyze an async function body without executing it or starting Node.js.

## Get started

Reference `Shin.EditorKit.JavaScript` in a .NET 10 project. Use matching versions of all Shin EditorKit packages.

```csharp
using EditorKit.JavaScript;

var context = new JavaScriptContext([
    new("request", "object") { AdditionalProperties = false },
    new("request.id", "number", "Product identifier")
]) { CheckHostReferences = true };

var language = JavaScriptLanguage.CreateFunctionBody(context);
```

Assign the language to a view and try `return request.`. A module uses a different entry point: `JavaScriptLanguage.Create("sql", sql)` routes a bare tagged template to your SQL provider while keeping interpolations in JavaScript.

For strict TypeScript bodies add `Shin.EditorKit.TypeScript.Runtime` and use
`TypeScriptLanguageService.CreateFunctionBody` with your own declarations.
See the [typed editor guide](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/typescript.md).
Plain JavaScript editing still needs no runtime.

RC.12 recognizes local names introduced by nested destructuring. The TypeScript worker reuses unchanged host declarations across edits and sends a fresh binding when the context changes.

![JavaScript name completion inside an interpolated SQL template](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/js-bindings.png)

[Function bodies, contracts and tagged templates](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/embedding.md#javascript-function-bodies) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
