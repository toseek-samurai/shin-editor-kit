<p align="center">
  <img src="docs/shin-editorkit.png" width="76" height="76" alt="">
</p>

<h1 align="center">Shin EditorKit</h1>

<p align="center">
  <strong>A native code editor for Avalonia and WPF, built for the languages inside your app.</strong><br>
  .NET 10 &nbsp; · &nbsp; Windows, macOS, Linux &nbsp; · &nbsp; Apache 2.0
</p>

<p align="center">
  <a href="#try-the-playground">Try the Playground</a> &nbsp; / &nbsp;
  <a href="https://www.nuget.org/packages/Shin.EditorKit.Avalonia/">NuGet</a> &nbsp; / &nbsp;
  <a href="docs/package.md">Quickstart</a> &nbsp; / &nbsp;
  <a href="docs/README.md">Documentation</a> &nbsp; / &nbsp;
  <a href="CHANGELOG.md">Changelog</a> &nbsp; / &nbsp;
  <a href="https://github.com/toseek-samurai/shin-editor-kit/actions/workflows/ci.yml">CI</a>
</p>

![Shin EditorKit completing a PostgreSQL column in a JavaScript template, with the original revision pinned on the right](docs/sql-columns.png)

Type `p.` in a SQL template and see columns from your catalog. Move inside
`${productId}` and get JavaScript names instead. Pin the original on the right
while you experiment on the left. The Playground supplies the schema, so no database is needed.

### What's new in RC.12

- Preview [SQL keyword edits](docs/stage-5.md#sql-keyword-actions) inside JavaScript templates. Quoted text and interpolations stay intact.
- Reuse [TypeScript host declarations](docs/typescript.md) across edits. JavaScript distinguishes local bindings from host names in nested destructuring.
- Fold code with a compatible [language server](docs/lsp.md) and send incremental changes to peers that support them.
- Put context notices in a Problems panel without marking every line as an error. See the [release notes](CHANGELOG.md#100-rc12).

## Try the Playground

For local projects, cross-file TypeScript navigation, Python with Pyright, and
embedded HTML, CSS and JavaScript, try the [Workspace lab](labs/README.md).
These experiments are available from source only, outside the NuGet packages.

Clone this repository and run from its root with a .NET 10 SDK and a desktop session:

```sh
dotnet run --project samples/EditorKit.Playground -c Release
```

Open **catalog.js** to try the example above. In **notebook.md**, correct a JSON value
inside a Markdown fence and undo it from the other pane. The samples are local and disposable.
See the [guided tour](docs/playground.md) for more examples and shortcuts.

## Put an editor in your app

The examples target **1.0.0-rc.12**. Check [NuGet](https://www.nuget.org/packages/Shin.EditorKit.Avalonia/#versions-body-tab)
for indexed prereleases. In an Avalonia 12 app targeting .NET 10, add the control and JSON provider:

```sh
dotnet package add Shin.EditorKit.Avalonia --version "[1.0.0-rc.12]"
dotnet package add Shin.EditorKit.Json --version "[1.0.0-rc.12]"
```

Create the editor on the UI thread after Avalonia starts. This schema allows two values for `mode`:

```csharp
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Json;

var editor = new CodeEditor
{
    Document = new EditorDocument("""{"mode":"dark"}"""),
    Language = JsonLanguage.Create("""
        {"type":"object","properties":{"mode":{"enum":["dark","light"]}}}
        """)
};
```

Set the window's `Content` to `editor`. Change `"dark"` to `"Dark"` to see a diagnostic.
For [WPF](docs/stage-6.md#embed-in-wpf), use `Shin.EditorKit.Wpf` and assign the same
provider to `LanguageServices`. Neither control hosts a browser.

## What you can build

| In your application | Start here |
| --- | --- |
| A split editor with shared undo, pinned revisions and multiple carets | [Documents and views](docs/embedding.md#first-view) |
| A query workbench with scoped tables, index advice and PostgreSQL plans | [PostgreSQL and ClickHouse](docs/stage-5.md#supply-sql-metadata) |
| A script editor that knows your functions, parameters and return types | [JavaScript host contracts](docs/embedding.md#javascript-function-bodies) |
| A notebook with diagnostics and fixes inside nested languages | [Markdown, JavaScript and JSON](docs/stage-4.md) |
| A code pane with signatures, definitions and references | [C# with Roslyn](docs/stage-5.md#c-with-roslyn) or [a local language server](docs/lsp.md) |
| A custom language with your own vocabulary and quick fixes | [Language SDK](docs/stage-3.md) and [Orbit sample](samples/EditorKit.Orbit) |

[![A proposed JSON correction in a Markdown notebook](docs/notebook-fix.png)](docs/stage-4.md)

See the [package map](docs/package.md#package-map) for all ten packages.
Your app decides which metadata to expose, when to save and whether to run code.
The [core](src/EditorKit.Core) has no package dependencies. Choose a desktop view
and only the providers you need. A language server and the
[TypeScript runtime](docs/embedding.md#optional-typescript-inference) are separate opt-ins.

## Verify

[![CI](https://github.com/toseek-samurai/shin-editor-kit/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/toseek-samurai/shin-editor-kit/actions/workflows/ci.yml)

CI builds one candidate and tests those same packages on Linux, macOS and Windows.
For a quick source check:

```sh
dotnet build EditorKit.slnx -c Release
dotnet test --solution EditorKit.slnx -c Release --no-build
dotnet run --project samples/EditorKit.Playground -c Release --no-build -- --smoke
```

[Package verification](docs/packaging.md) · [Performance and limits](docs/performance.md) · [Windows hosts](docs/stage-6.md) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)

## License

Shin EditorKit is licensed under the [Apache License 2.0](LICENSE).
The [Playground icon font](samples/EditorKit.Playground/Assets/Lucide/LICENSE)
and [optional runtime assets](docs/packaging.md#optional-typescript-runtime) keep their upstream licenses.
