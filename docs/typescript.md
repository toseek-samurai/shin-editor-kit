# TypeScript function bodies

Use matching **Shin.EditorKit.JavaScript** and **Shin.EditorKit.TypeScript.Runtime**
packages. A JavaScript-only document does not require this worker.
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

## Host contracts in RC.9

Set `JavaScriptParameter.SchemaType` to a key in `TypeScriptBodyOptions.Schemas`
to check a complete argument, including its root, arrays, optional keys and
literal unions. If no schema matches, the existing field list still applies.
For example, `new JavaScriptParameter("item", []) { SchemaType = "Request" }`
uses the same named schema as the input above. Type names are not raw TypeScript.

For homogeneous arrays, a positive integer `minItems` guarantees the first
element under checked indexing. It does not require a tuple of the full length:
runtime validation still owns the exact lower bound. An ordinary array still
requires a check. Hosts that actually provide a narrowing helper can supply a
trusted ambient declaration, such as
`declare function hasRows<T>(rows: T[]): rows is [T, ...T[]];`, via
`TypeScriptRuntime.CreateProvider`. Scope that provider to those editors.
The declaration never creates a runtime function. Never take declarations
from user input or an external schema.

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
