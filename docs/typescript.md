# TypeScript function bodies

Use matching **Shin.EditorKit.JavaScript** and **Shin.EditorKit.TypeScript.Runtime**
packages from the RC.8 candidate. A JavaScript-only document does not require this worker.
This provider targets async script bodies, not a tsconfig project or a Node REPL.

```csharp
using System.Text.Json;
using EditorKit.JavaScript;

// Own one service per application or trust boundary. Dispose with the host.
using var service = new TypeScriptLanguageService(() => TypeScriptRuntime.CreateProvider());
var context = new JavaScriptContext([new("input", "Request")]);
var options = new TypeScriptBodyOptions
{
    Restricted = true,
    Schemas = new Dictionary<string, JsonElement>
    {
        ["Request"] = JsonElement.Parse("""{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
        ["Reply"] = JsonElement.Parse("""{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}""")
    },
    OutputType = "Reply"
};
var language = service.CreateFunctionBody(context, options);
// Assign language to the same editor without replacing the document.
```

Try `const key: Request["id"] = input.id; return { key } satisfies Reply;`.
Change the returned key to a number. Diagnostics, completions, signatures and
local definitions use original UTF-16 offsets. Keep the same document on a
language change, replace its language when declarations change and discard
outstanding results for the old context. Cast the analyzer to `TypeScriptBody`
for async static call discovery and explicit output inference. Never automatically
apply inferred schemas.

The type projection understands scalar and object schemas, required fields,
arrays, enum values, unions and named local references. It is not JSON validation.
Supply ambient libraries through the trusted provider, never from script paths.
No filesystem project is loaded. Strict checks include ES2023, checked indexing,
exact optional properties, explicit returns and erasable syntax. Restricted mode
adds host diagnostics, not a runtime policy or authorization boundary.

The private worker starts on demand, serializes requests and releases the process
after 30 seconds idle. Dispose when the host closes. Limits: 65,536 UTF-16 code units,
1 MiB per request/response and a 10 second compiler deadline. An unavailable worker
produces an informational diagnostic, not a user syntax error. See [runtime setup](embedding.md#optional-typescript-inference).
