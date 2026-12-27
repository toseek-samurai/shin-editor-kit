# EditorKit

An experimental, embeddable .NET desktop code editor. One in-memory document can drive multiple native views. Each view owns its own selections, viewport and zoom; edits and history belong to the document.

![EditorKit Playground with two independently scrolled views of a TypeScript sample](docs/playground.png)

[Embedding guide](docs/embedding.md) · [Language SDK](docs/stage-3.md) · [Injections](docs/stage-4.md) · [Performance](docs/performance.md) · [Glossary](GLOSSARY.md)

## Run the playground

Install a .NET 10 SDK, open `EditorKit.slnx` in Rider or use the CLI from this directory:

```sh
dotnet run --project samples/EditorKit.Playground -c Release
```

On Linux you need a working graphical session and the [Avalonia desktop dependencies](https://docs.avaloniaui.net/docs/supported-platforms). See [platform checks](docs/stage-0.md) for the tested WSLg setup.

The samples are synthetic. Change a line in one pane and undo in the other. Try a 100,000-line log or a single 1 MiB ASCII line. The inspector reports the active view's retained line layouts and last CPU draw time, plus managed memory for the process. Samples keep edits while the playground runs. **No document is saved to disk.**

Pin a revision in pane B, then select several lines in A and press Tab or Shift+Tab. The block changes as one transaction. B stays read-only until you unpin it. Switching samples or closing the split releases the pinned view. An asterisk marks a modified revision.

Use the toolbar to toggle soft wrapping and line numbers for the active pane. Open Find with Cmd+F on macOS or Ctrl+F on Windows/Linux. Only the active pane is searched. Replace All is a single undoable edit. A pinned view supports searching but not replacement.

## Edit several places at once

In **orbit.ts**, click inside `radius`. Press Cmd+Shift+L on macOS or Ctrl+Shift+L on Windows/Linux.
Type `distance` to replace all five occurrences. Undo once to restore the text and selections.
Option/Alt+click toggles another cursor. Escape keeps just the primary range.
See [all gestures](docs/stage-2.md#multiple-selections) and [the host API](docs/embedding.md#multiple-selections).

## Try the language SDK

Open **palette.json**, put the caret on a blank line between `preview` and `typography`, and press Ctrl+Space or use the lightbulb. Select `mode` and press Enter. The default is selected: type `l` and accept `light` with Tab. Try an invalid value. Click an [inline message](docs/stage-4.md#inline-diagnostics) or press F8 to inspect the problem. Shift+F8 goes back. Hover over a key or use F1. The gutter chevrons collapse blocks independently in either pane.

![Local schema completion and a pinned revision in the Playground](docs/json-completion.png)

Open **routes.orbit** to try a language supplied by the host. Click the issue count: the lowercase station name is intentional. Accept the proposed correction with Enter, or cancel with Escape. After `from` or `to`, type a space and the first letter of a station. The catalog comes from the host, not from JSON or the control.

![An explicit station correction in Orbit](docs/orbit-fix.png)

The [language SDK guide](docs/stage-3.md) explains the two provider interfaces, supported local schema keywords, cancellation and editing limits.

## Edit embedded code

Open **notebook.md** to edit JSON and JavaScript in Markdown fences. Open **catalog.js** to compare column completion after `p.` with JavaScript suggestions inside `${productId}`. [Language injections](docs/stage-4.md) map both directions, including corrections and Undo. The data is synthetic and no code runs.

![Column suggestions inside a tagged SQL template](docs/sql-columns.png)

## Use language services

Open **Inventory.cs**. Use F12 on `Quote` to select its definition, Shift+F12 to cycle through uses,
and Ctrl+Shift+Space inside a call to inspect its parameters. **products.pg.sql** and **events.ch.sql**
use separate PostgreSQL and ClickHouse catalogs. No database is required. See the
[language services guide](docs/stage-5.md) for host-supplied compilations, schemas, indexes and validators.

![ClickHouse column completion from an offline catalog](docs/clickhouse-columns.png)

## Embed the prototype

Reference [EditorKit.Avalonia](src/EditorKit.Avalonia/EditorKit.Avalonia.csproj) from an Avalonia 12 desktop project, or build the packages with `dotnet pack EditorKit.slnx -c Release`. The local feed is `artifacts/packages/`; the [control guide](docs/stage-2.md) covers installing the preview. EditorKit.Json is optional. Nothing is published by packing.

```xml
<editor:CodeEditor xmlns:editor="using:EditorKit.Avalonia"
                   Document="{Binding Source}" FontSize="15" />
```

```csharp
using EditorKit.Core;

public sealed class Workspace
{
    public EditorDocument Source { get; } = new("const distance = 42;");
}
```

Bind a second control to the same instance for another live view, or give it `EditorDocument.ReadOnly(Source.Snapshot)` for a stable comparison. A standalone control starts with its own empty document. UI code can plug in a line-local colorizer; see [SampleColors](samples/EditorKit.Playground/SampleColors.cs). Neither the core nor the control depends on a specific language, remote service or another source editor.

## Verify

```sh
dotnet build EditorKit.slnx -c Release
dotnet test --solution EditorKit.slnx -c Release --no-build
dotnet run --project samples/EditorKit.Playground -c Release --no-build -- --smoke
dotnet run --project benchmarks/EditorKit.Comparison -c Release --no-build
```

The native smoke opens a window, exercises the synthetic samples, saves only its own rendered views under `artifacts/smoke/`, then exits. It requires an active desktop. The comparison measures buffered edits, not GUI performance. Add `-- --language` to the benchmark command for the JSON probe.

The separate [WPF probe](samples/EditorKit.WpfProbe) shares the editing core and has no Avalonia dependency. On Windows:

```powershell
dotnet run --project samples/EditorKit.WpfProbe -c Release
dotnet run --project samples/EditorKit.WpfProbe -c Release -- --smoke
```

## Project status

Stage 5 introduces [local C# and SQL services](docs/stage-5.md). Stage 4 adds [inline diagnostics](docs/stage-4.md#inline-diagnostics), [multiple selections](docs/stage-2.md#multiple-selections) and [embedded languages](docs/stage-4.md) on top of the [language SDK](docs/stage-3.md), [persistent document](docs/stage-1.md) and [embeddable control](docs/stage-2.md). The control is custom-drawn, not a wrapper around a browser, TextBox or AvaloniaEdit. The latter is referenced **only** by the comparison project. See the [native host experiments](docs/stage-0.md) for the initial platform checks. There is no stable public API or public package.

## License

EditorKit is licensed under the [Apache License 2.0](LICENSE).

The playground bundles the [Lucide](https://lucide.dev/license) icon font from `lucide-static@0.468.0` with its [upstream license](samples/EditorKit.Playground/Assets/Lucide/LICENSE). That license applies to the font, not the rest of the project.
