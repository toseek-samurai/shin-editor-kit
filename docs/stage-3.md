# Stage 3: language SDK, JSON and Orbit

See [embedding and extension recipes](embedding.md) for the provider example, quick fixes and host lifecycle.

The editor works without any language. The optional [JSON adapter](../src/EditorKit.Json) references Core and the .NET runtime only. It contains no controls, sample schema, remote discovery or editor-specific theme.

## Use JSON in a host

Pack the solution as described in [stage 2](stage-2.md). In a .NET 10 Avalonia application reference both local packages:

```xml
<PackageReference Include="EditorKit.Avalonia" Version="0.2.0-beta.16" />
<PackageReference Include="EditorKit.Json" Version="0.2.0-beta.16" />
```

```csharp
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Json;

var language = JsonLanguage.Create("""
    {
      "type": "object",
      "required": ["mode"],
      "additionalProperties": false,
      "properties": {
        "mode": {
          "type": "string", "enum": ["dark", "light", "system"],
          "description": "Color scheme used by the editor."
        },
        "preview": { "type": "boolean", "default": false }
      }
    }
    """);
var view = new CodeEditor
{
    Document = new EditorDocument("{\n  \n}"),
    Language = language
};
```

Place the caret inside the object after attaching the view. Ctrl+Space requests suggestions explicitly. A host button can call `view.Focus()` followed by `view.ShowCompletions()`. Arrows change selection. Enter, Tab or clicking accepts the highlighted item. Escape dismisses the popup. A property template selects its editable value or positions the caret inside empty quotes, brackets or braces. Acceptance is one undoable replacement. The JSON template has one stop. Other providers may supply [more fields and additional edits](stage-7.md#completion-and-fields).

Hover or F1 displays a diagnostic or the type and documentation of a token. Read `Analysis.Diagnostics` on `AnalysisChanged` to implement a problems list. A null analysis is pending or unavailable, not a clean bill of health. Use [inline diagnostics](stage-4.md#inline-diagnostics) and F8 / Shift+F8 in an attached control. The [Playground](../samples/EditorKit.Playground/MainWindow.axaml.cs) also shows an issue count in the color of the highest severity. Click a gutter chevron or use Ctrl+M on an opening line to fold. Folded views retain the delimiters and hide interior lines. Selecting a hidden position reveals it. Folding does not change the document, a second view or history.

## Provider contract

- The host constructs an [EditorLanguage](../src/EditorKit.Core/EditorLanguage.cs) with an analyzer, completion provider, or both. Assign it to one view. Replace it to change schema/context; set it to null to remove services. No global registry or automatic extension loading.
- A provider reads immutable snapshots on workers. Shared providers must be safe for concurrent requests from different views. Only `IsTrigger` is synchronous on the input thread. Keep it cheap. The provider never writes to a document or touches controls.
- Return sorted, non-overlapping syntax tokens. Spans are half-open, absolute UTF-16 offsets. Diagnostics may be empty spans at EOF. Fold bounds are inclusive zero-based logical lines. The view maps visible tokens to theme colors and clips underline geometry to visual rows. Line-local host highlighting remains available without an analysis.
- `CompletionRequest` carries the snapshot and caret offset. Return a replacement containing the caret and optionally a selection relative to the inserted text. The host checks document, context, request, focus and caret. `TryApply` also rejects stale revisions, selections, read-only documents, grapheme/CRLF splits, invalid ranges and edits exceeding the undo budget.
- Analysis and completion have independent queues per view. Each admits one running and one replaceable pending request. Check cancellation frequently. A superseded response is discarded even when an extension ignores cancellation. A blocked extension can still delay subsequent work on its queue. Detaching releases the view's active bindings. Provider errors surface through `LanguageFailed`; do not log document contents.

## Local JSON vocabulary and limits

`JsonLanguage.Create()` uses strict System.Text.Json parsing with duplicate-key warnings. Passing a trusted local schema string adds these features:

| Keywords | Behavior |
| --- | --- |
| `type` | One of object, array, string, boolean, number, integer or null. |
| `properties`, `required`, `additionalProperties` | Nested property schemas, required names first, missing-key checks, optional rejection of unknown keys. Only boolean additionalProperties. |
| `items` | One schema for all elements of an array, including nested objects. |
| `enum` or `const`, `default`, `description` | Exact JSON choices, template seed and documentation. Defaults are insertion hints; no automatic mutation. |
| `minLength`, `maxLength` | String length in Unicode scalar values. |
| `minItems`, `maxItems` | Array size. |
| `$ref` | Only a single named entry in root `#/$defs/` or `#/definitions/`; escape slash as `~1` and tilde as `~0`. No sibling constraints, recursion or external references. |

`title`, `$id` and `$schema` are ignored annotations. Unsupported keywords are rejected at setup. The document cannot choose a schema. No filesystem access, callbacks into a toolchain or network requests. This is a subset for editing, not standards-complete JSON Schema validation or a substitute for application validation.

The parser reports the first syntax error, converted from UTF-8 byte positions. A separate lexical pass keeps highlighting and completion usable while typing incomplete text. Structural validation and folds use a syntactically valid document. Unsupported or deeply malformed input may not offer completions. A changed revision is fully validated after a short debounce. [Lexical reuse](performance.md) avoids duplicate scans. JSON offers explicit fixes for a trailing comma and unambiguous enum casing; for other invalid enum values, use Ctrl+. to choose among the offered alternatives. No silent changes. Maximum input: 1,048,576 UTF-16 units, 131,072 lexical tokens and depth 64. Beyond the size or token budget the adapter returns an informational diagnostic and no suggestions. Up to 100 diagnostics are kept.

## Verification

Use the [standard commands](../README.md#verify). [Provider tests](../tests/EditorKit.Tests/JsonLanguageTests.cs) cover edits, escaping, incomplete prefixes, Unicode, schema scope, stale results and size limits. The [native smoke](../samples/EditorKit.Playground/MainWindow.LanguageSmoke.cs) exercises the JSON sample with a pinned pane, control events, popup selection, error navigation, folding, cross-view undo, superseded work and provider failure. It saves synthetic frames under `artifacts/smoke/`. The [WPF sample](stage-6.md) also tests JSON completion and fixes.

[Orbit](../samples/EditorKit.Orbit/OrbitLanguage.cs) is the second adapter. It uses only the public Core contracts and host-supplied stations. Its diagnostics, quick fixes, completions, templates, hover and folds share the same presentation as JSON. The native smoke verifies both. `orbit.ts` uses a line colorizer. A [separate two-file example](lsp.md#try-typescript) opts in to a TypeScript server. See [stage 4](stage-4.md) for language projections. No external language server is required.
