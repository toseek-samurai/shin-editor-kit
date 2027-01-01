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

Starting with RC.11, `CreateFunctionBody` snapshots the schema dictionary
and detaches its elements before returning. Keep the owning `JsonDocument`
alive until then. On older packages pass detached elements. Use the exact
case of the schema key for `OutputType`, even with a case-insensitive host
dictionary. Recreate the language for a changed contract, even when the
source text is unchanged.

## Native checking in RC.10

RC.10 adds native TypeScript 7.1.2 diagnostics to the packaged
`TypeScriptRuntime.CreateProvider()`. It checks a virtual body with the
provided contracts and standard library, not a file in the caller's project.
The worker updates snapshots between requests. Positions still refer to the
original text, including CRLFs and surrogate pairs. If checking fails, handle
`ts.unavailable` as an incomplete check, never as approval. There is no
automatic retry with an older compiler.

Tokens, completions, navigation, signature help and output inference still
use the bundled 5.9.3 language service. Constructing a custom provider with
your own Node and JavaScript compiler paths does not enable the native checker.

Use `HostRules` to describe the host's calling convention independently of types:

```csharp
options = options with
{
    HostRules = new TypeScriptHostRules
    {
        DirectCalls = [new("db.run") { RequireAwait = true, ArgumentCount = 1 }],
        ForbiddenPaths = ["Object.setPrototypeOf"]
    }
};
```

Register the actual host function in the context and create a new language
with these options. The example allows `await db.run(input)` but flags
aliasing the global method or omitting the await. A local binding named
`db` is not the host object. To supply a generic callback type, use
`JavaScriptMember.AmbientType` with a trusted alias declared by the provider.
These rules do not enforce security or replace validation by the host.

## Host contracts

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

Starting with RC.12 the worker retains one binding per serialized stream.
Identical parameter and result fields share a descriptor within a host frame.
A new language or worker receives the complete binding. Static call discovery
checks shadowing against the supplied source and resolves the resulting names
in the host vocabulary without sending its declarations. This does not change
the frame limit or grant access to additional symbols.
