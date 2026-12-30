# EditorKit

An embeddable .NET desktop code editor. One in-memory document can drive multiple native views. Each view owns its own selections, viewport and zoom; edits and history belong to the document.

![EditorKit Playground with two independently scrolled views of a TypeScript sample](docs/playground.png)

[Embedding guide](docs/embedding.md) · [Commands and extensions](docs/stage-7.md) · [Language SDK](docs/stage-3.md) · [Injections](docs/stage-4.md) · [Performance](docs/performance.md) · [Glossary](GLOSSARY.md)

## Run the playground

Install a .NET 10 SDK, open `EditorKit.slnx` in Rider or use the CLI from this directory:

```sh
dotnet run --project samples/EditorKit.Playground -c Release
```

On Linux you need a working graphical session and the [Avalonia desktop dependencies](https://docs.avaloniaui.net/docs/supported-platforms). See [platform checks](docs/stage-0.md) for the tested WSLg setup.

The samples are synthetic. Change a line in one pane and undo in the other. Try a 100,000-line log or a single 1 MiB ASCII line. The inspector reports the active view's retained line layouts and last CPU draw time, plus managed memory for the process. Samples keep edits while the playground runs. **No document is saved to disk.**

Pin a revision in pane B, then select several lines in A and press Tab or Shift+Tab. The block changes as one transaction. B stays read-only until you unpin it. Switching samples or closing the split releases the pinned view. An asterisk marks a modified revision.

Use the toolbar to toggle soft wrapping and line numbers for the active pane. Open Find with Cmd+F on macOS or Ctrl+F on Windows/Linux. Only the active pane is searched. Replace All is a single undoable edit. A pinned view supports searching but not replacement. Select `.*` for bounded regex search. Replacements are literal.

Open the editor context menu to enable automatic bracket pairs, format a selection or choose a quick fix. Try Alt+Shift+F in JSON or C#. For a separate typed project, see the [optional TypeScript sample](docs/lsp.md#try-typescript).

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

Use **Plan** in the original PostgreSQL sample to compare catalog hints with a
[sample query plan](docs/stage-5.md#postgresql-query-plans). An edit closes the plan.

The [optional LSP adapter](docs/lsp.md) connects to a trusted local language server.
Try C++ with an installed clangd: pass `-- --clangd /absolute/path/to/clangd` to the playground command.
Use F12 to navigate from **order.cpp** to **pricing.hpp**, or F2 to preview a rename.
The default launch does not start a server.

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

The [CI workflow](.github/workflows/ci.yml) builds one set of prerelease packages and
checks those same bytes on Ubuntu, macOS and Windows. To reproduce the
[package and consumer checks](docs/packaging.md) locally from a Git checkout:

```sh
dotnet run --project eng/Packages -c Release -- pack --with-typescript
dotnet run --project eng/Packages -c Release -- verify --with-typescript
```

Use a clean checkout and an empty `artifacts/candidate/` (or pass a new directory to both commands).
For RC qualification, also [compare against the pinned API baseline](docs/packaging.md#api-baseline) as CI does.
Omit `--with-typescript` on both commands for just the nine library packages.
The [optional runtime](docs/packaging.md#optional-typescript-runtime) lets an
application [infer JavaScript return shapes](docs/embedding.md#optional-typescript-inference)
without installing Node or TypeScript on the user's machine.
The verification runs native windows and needs a display. Neither command publishes.
For ordinary development against project references:

```sh
dotnet build EditorKit.slnx -c Release
dotnet test --solution EditorKit.slnx -c Release --no-build
dotnet run --project samples/EditorKit.Playground -c Release --no-build -- --smoke
dotnet run --project benchmarks/EditorKit.Comparison -c Release --no-build
```

The native smoke opens a window, exercises the synthetic samples, saves only its own rendered views under `artifacts/smoke/`, then exits. It requires an active desktop. The comparison measures buffered edits, not GUI performance. Add `-- --language` to the benchmark command for the JSON probe.

For a [timed desktop workload](docs/performance.md#desktop-endurance), use
`dotnet run --project samples/EditorKit.Playground -c Release -- --soak-seconds 600`.
For the [large-file probe](docs/performance.md#large-files) with two live views, run
`dotnet run --project samples/EditorKit.Playground -c Release -- --large-smoke`.
See [input and accessibility](docs/stage-6.md#input-and-accessibility) for the IME, scaling and Windows UI Automation checks.

For [native WPF and WinForms embedding](docs/stage-6.md), open `EditorKit.Windows.slnx`. The WPF package has no Avalonia dependency. The WinForms sample shares a document across both toolkits. On Windows:

```powershell
dotnet build EditorKit.Windows.slnx -c Release
dotnet run --project samples/EditorKit.WpfProbe -c Release
dotnet run --project samples/EditorKit.WpfProbe -c Release -- --smoke
dotnet run --project samples/EditorKit.WinForms -c Release -- --smoke
```

## Project status

**1.0.0-rc.4** is a release candidate, not a NuGet.org release. It keeps the
RC.3 editor API and preserves [SQL highlighting](docs/stage-5.md#supply-sql-metadata)
before incomplete tokens without diagnosing a synthetic statement. It retains
[opt-in host reference checks](docs/embedding.md#javascript-function-bodies)
and snapshot-bound host diagnostics. The [macOS package probe](docs/packaging.md#optional-typescript-runtime)
preserves the signature of the bundled Node executable.
The control is custom-drawn, not a wrapper around a browser, TextBox or AvaloniaEdit.
The latter is referenced **only** by the comparison project. See [extension contracts](docs/stage-7.md),
[beta evidence](docs/beta.md) and [remaining release checks](docs/packaging.md#before-a-future-publication).

Start with the [document model](docs/stage-1.md) and [embeddable control](docs/stage-2.md).
Explore [language services](docs/stage-5.md), [LSP sessions](docs/lsp.md) and
[Windows hosts](docs/stage-6.md). The [initial host experiments](docs/stage-0.md)
record the prototype baselines.

## License

EditorKit is licensed under the [Apache License 2.0](LICENSE).

The playground bundles the [Lucide](https://lucide.dev/license) icon font from `lucide-static@0.468.0` with its [upstream license](samples/EditorKit.Playground/Assets/Lucide/LICENSE). That license applies to the font, not the rest of the project.
