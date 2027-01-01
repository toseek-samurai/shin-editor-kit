# Shin EditorKit quickstart

[All guides](README.md) · [Embedding](embedding.md) · [Playground tour](playground.md)

This guide targets [Shin EditorKit](https://www.nuget.org/packages/Shin.EditorKit.Core/#versions-body-tab)
**1.0.0-rc.12** for .NET 10. Once indexed, install it from nuget.org or enable **Include prerelease**
in your IDE. No source checkout is needed to use the packages. To see the
controls before integrating, [run the Playground](playground.md#run-the-playground).

## Try Core in a console

With the .NET 10 SDK, start in a directory outside this repository:

```sh
dotnet new console -o ShinDemo --framework net10.0 --no-restore
cd ShinDemo
dotnet package add Shin.EditorKit.Core --version "[1.0.0-rc.12]"
```

Replace the contents of `Program.cs` with this example and run `dotnet run`:

```csharp
using EditorKit.Core;

var document = new EditorDocument("name");
var before = document.Snapshot;
document.Replace(new TextPoint(0, 0), document.End, "title");
Console.WriteLine($"{before.GetText()} -> {document.GetText()}");
document.Undo();
Console.WriteLine(document.GetText());
```

Expected output:

```text
name -> title
name
```

To test a source change instead, use a separate [local development feed](stage-2.md#install-locally).

## Add a desktop view

In an existing **Avalonia 12.1.4** desktop app, reference
the control and any desired providers. Core is transitive. For a JSON editor:

```xml
<ItemGroup>
  <PackageReference Include="Shin.EditorKit.Avalonia" Version="[1.0.0-rc.12]" />
  <PackageReference Include="Shin.EditorKit.Json" Version="[1.0.0-rc.12]" />
</ItemGroup>
```

Create this window on the UI thread after initializing Avalonia with a theme:

```csharp
using Avalonia.Controls;
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Json;

public sealed class SettingsWindow : Window
{
    public EditorDocument Draft { get; } = new("""{"mode":"dark"}""");

    public SettingsWindow()
    {
        Content = new CodeEditor
        {
            Document = Draft,
            Language = JsonLanguage.Create("""
                {"type":"object","properties":{"mode":{"enum":["dark","light"]}}}
                """),
            TabSize = 2
        };
    }
}
```

Set it as the application's main window. Replace `dark` with `Dark`, inspect the issue
with F8, then undo. For plain text omit the JSON package, import and language assignment.
See [data binding and lifecycle](embedding.md#first-view) for selection after attachment,
multiple views, cancellation and saving.

For **WPF** reference [the Windows control](stage-6.md#embed-in-wpf) and bind
`LanguageServices` rather than `Language`. Windows Forms can [host either adapter](stage-6.md#embed-in-winforms).

## Package map

Choose one control and add providers as needed. Each link opens the README included in that package.

| Package | Use it for |
| --- | --- |
| [Shin.EditorKit.Core](../src/EditorKit.Core/README.md) | Nonvisual editing, immutable snapshots, history and search |
| [Shin.EditorKit.Avalonia](../src/EditorKit.Avalonia/README.md) | Native Windows, macOS and Linux views |
| [Shin.EditorKit.Wpf](../src/EditorKit.Wpf/README.md) | Native Windows views without Avalonia |
| [Shin.EditorKit.Json](../src/EditorKit.Json/README.md) | Local schema hints, diagnostics and fixes |
| [Shin.EditorKit.Sql](../src/EditorKit.Sql/README.md) | PostgreSQL and ClickHouse catalogs, validators and estimated PostgreSQL plans |
| [Shin.EditorKit.JavaScript](../src/EditorKit.JavaScript/README.md) | Host-defined script context and tagged templates |
| [Shin.EditorKit.Markdown](../src/EditorKit.Markdown/README.md) | Fenced code blocks with child providers |
| [Shin.EditorKit.CSharp](../src/EditorKit.CSharp/README.md) | Roslyn diagnostics, symbols and signatures |
| [Shin.EditorKit.Lsp](../src/EditorKit.Lsp/README.md) | Sessions with a trusted local server |
| [Shin.EditorKit.TypeScript.Runtime](../eng/TypeScriptRuntime/README.md) | Optional TypeScript diagnostics and explicit JavaScript inference |

Install [the optional runtime](https://www.nuget.org/packages/Shin.EditorKit.TypeScript.Runtime/1.0.0-rc.12)
alongside JavaScript for TypeScript bodies or [explicit TypeScript inference](embedding.md#optional-typescript-inference).
The controls and language providers do not install it.

## RC.12

Keep all library and runtime versions aligned. No DLL or namespace changes.

- Core: `LanguageAnalysis.Notices` carries contextual findings separately from
  inline diagnostics. Composite languages translate both to host offsets.
  Hosts can show notices in a problems list without adding inline markers.
- SQL: `CodeActions` offers reviewed upper/lowercase changes to recognized
  keywords in a selection or at the caret, including mapped template text.
- JavaScript and TypeScript: better recognition of shadowed names, repeated
  host fields share a wire descriptor, and edits reuse the active binding.
- LSP: negotiated folding and incremental sync. Changing a dependency
  invalidates its dependent reports.

The [Workspace lab](../labs/README.md), file model, language integrations
and Workbench are **source-only**, not additional NuGet packages.

## Upgrading from RC.4

Change **package IDs**, including central version entries and source mappings,
from `EditorKit.*` to `Shin.EditorKit.*`. Pin the same version for all direct
references. Remove old references, restore and rebuild. Do not mix both IDs.

Keep C# imports, XAML namespaces, DLL names and `EditorKit-TypeScript` unchanged.
For example, reference `Shin.EditorKit.Wpf` in the project and keep
`clr-namespace:EditorKit.Wpf;assembly=EditorKit.Wpf` in XAML.
