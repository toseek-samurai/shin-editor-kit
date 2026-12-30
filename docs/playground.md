# Shin EditorKit Playground

[Quickstart](package.md) · [All guides](README.md) · [Playground source](../samples/EditorKit.Playground)

![Two views of the same TypeScript sample with independent scroll positions](playground.png)

## Run the playground

Install a .NET 10 SDK, open `EditorKit.slnx` in Rider or use the CLI from the repository root:

```sh
dotnet run --project samples/EditorKit.Playground -c Release
```

On Linux you need a working graphical session and the [Avalonia desktop dependencies](https://docs.avaloniaui.net/docs/supported-platforms). See [platform checks](stage-0.md) for the tested WSLg setup.

The samples are synthetic. Change a line in one pane and undo in the other. Try a 100,000-line log or a single 1 MiB ASCII line. The inspector reports the active view's retained line layouts and last CPU draw time, plus managed memory for the process. Samples keep edits while the playground runs. **No document is saved to disk.**

Pin a revision in pane B, then select several lines in A and press Tab or Shift+Tab. The block changes as one transaction. B stays read-only until you unpin it. Switching samples or closing the split releases the pinned view. An asterisk marks a modified revision.

Use the toolbar to toggle soft wrapping and line numbers for the active pane. Open Find with Cmd+F on macOS or Ctrl+F on Windows/Linux. Only the active pane is searched. Replace All is a single undoable edit. A pinned view supports searching but not replacement. Select `.*` for bounded regex search. Replacements are literal.

Open the editor context menu to enable automatic bracket pairs, format a selection or choose a quick fix. Try Alt+Shift+F in JSON or C#. For a separate typed project, see the [optional TypeScript sample](lsp.md#try-typescript).

## Edit several places at once

In **orbit.ts**, click inside `radius`. Press Cmd+Shift+L on macOS or Ctrl+Shift+L on Windows/Linux.
Type `distance` to replace all five occurrences. Undo once to restore the text and selections.
Option/Alt+click toggles another cursor. Escape keeps just the primary range.
See [all gestures](stage-2.md#multiple-selections) and [the host API](embedding.md#multiple-selections).

## Try the language SDK

Open **palette.json**, put the caret on a blank line between `preview` and `typography`, and press Ctrl+Space or use the lightbulb. Select `mode` and press Enter. The default is selected: type `l` and accept `light` with Tab. Try an invalid value. Click an [inline message](stage-4.md#inline-diagnostics) or press F8 to inspect the problem. Shift+F8 goes back. Hover over a key or use F1. The gutter chevrons collapse blocks independently in either pane.

![Local schema completion and a pinned revision in the Playground](json-completion.png)

Open **routes.orbit** to try a language supplied by the host. Click the issue count: the lowercase station name is intentional. Accept the proposed correction with Enter, or cancel with Escape. After `from` or `to`, type a space and the first letter of a station. The catalog comes from the host, not from JSON or the control.

![An explicit station correction in Orbit](orbit-fix.png)

The [language SDK guide](stage-3.md) explains the two provider interfaces, supported local schema keywords, cancellation and editing limits.

## Edit embedded code

Open **notebook.md** to edit JSON and JavaScript in Markdown fences. Open **catalog.js** to compare column completion after `p.` with JavaScript suggestions inside `${productId}`. [Language injections](stage-4.md) map both directions, including corrections and Undo. The data is synthetic and no code runs.

![JavaScript bindings suggested inside a SQL interpolation](js-bindings.png)

## Use language services

Open **Inventory.cs**. Use F12 on `Quote` to select its definition, Shift+F12 to cycle through uses,
and Ctrl+Shift+Space inside a call to inspect its parameters. **products.pg.sql** and **events.ch.sql**
use separate PostgreSQL and ClickHouse catalogs. No database is required. See the
[language services guide](stage-5.md) for host-supplied compilations, schemas, indexes and validators.

Use **Plan** in the original PostgreSQL sample to compare catalog hints with a
[sample query plan](stage-5.md#postgresql-query-plans). An edit closes the plan.

The [optional LSP adapter](lsp.md) connects to a trusted local language server.
Try C++ with an installed clangd: pass `-- --clangd /absolute/path/to/clangd` to the playground command.
Use F12 to navigate from **order.cpp** to **pricing.hpp**, or F2 to preview a rename.
The default launch does not start a server.

![ClickHouse column completion from an offline catalog](clickhouse-columns.png)



## Smoke tests and benchmarks

Run these from the repository root:

```sh
dotnet run --project samples/EditorKit.Playground -c Release -- --smoke
dotnet run --project benchmarks/EditorKit.Comparison -c Release
```

The native smoke opens a window, exercises the synthetic samples, saves only its own rendered views under `artifacts/smoke/`, then exits. It requires an active desktop. The comparison measures buffered edits, not GUI performance. Add `-- --language` to the benchmark command for the JSON probe.

For a [timed desktop workload](performance.md#desktop-endurance), use
`dotnet run --project samples/EditorKit.Playground -c Release -- --soak-seconds 600`.
For the [large-file probe](performance.md#large-files) with two live views, run
`dotnet run --project samples/EditorKit.Playground -c Release -- --large-smoke`.
See [input and accessibility](stage-6.md#input-and-accessibility) for the IME, scaling and Windows UI Automation checks.

For [native WPF and WinForms embedding](stage-6.md), open `EditorKit.Windows.slnx`. The WPF package has no Avalonia dependency. The WinForms sample shares a document across both toolkits. On Windows:

```powershell
dotnet build EditorKit.Windows.slnx -c Release
dotnet run --project samples/EditorKit.WpfProbe -c Release
dotnet run --project samples/EditorKit.WpfProbe -c Release -- --smoke
dotnet run --project samples/EditorKit.WinForms -c Release -- --smoke
```
