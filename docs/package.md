# Shin EditorKit quickstart

[All guides](README.md) · [Embedding](embedding.md) · [Playground tour](playground.md)

**1.0.0-rc.5** is a local release candidate for .NET 10. Use a local feed for this checkout.
No nuget.org publisher account is needed to try it. To see the controls before integrating,
[run the Playground](playground.md#run-the-playground).

## Try Core in a console

Run the first command from the repository root. Create the consumer **outside** the checkout
so it does not inherit the repository's build settings. This example uses a sibling directory.

```sh
dotnet pack EditorKit.slnx -c Release
dotnet new console -o ../ShinDemo --framework net10.0 --no-restore
```

Add a file named `NuGet.Config` to the consumer directory. Replace the example
path with the absolute path to the new feed. Sources are local to this project.
The specific mapping keeps unpublished package IDs on the local feed.

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="/absolute/path/to/shin-editor-kit/artifacts/packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Shin.EditorKit.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
```

From the consumer directory:

```sh
dotnet package add Shin.EditorKit.Core --version "[1.0.0-rc.5]"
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

For local rebuilds of the same version, restore to a fresh packages directory.
Ordinary packs are for development. Use the [verified candidate procedure](packaging.md)
to check release artifacts.

## Add a desktop view

In an existing **Avalonia 12.1.4** desktop app, use the same local feed and reference
the control and any desired providers. Core is transitive. For a JSON editor:

```xml
<ItemGroup>
  <PackageReference Include="Shin.EditorKit.Avalonia" Version="[1.0.0-rc.5]" />
  <PackageReference Include="Shin.EditorKit.Json" Version="[1.0.0-rc.5]" />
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

For **WPF** build [the Windows solution](stage-6.md#embed-in-wpf) and bind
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
| [Shin.EditorKit.TypeScript.Runtime](../eng/TypeScriptRuntime/README.md) | Optional app-local checker assets for explicit JavaScript inference |

The [runtime](packaging.md#optional-typescript-runtime) is built separately with
`--with-typescript`. The controls and language providers do not install it.

## Upgrading from RC.4

Change **package IDs**, including central version entries and source mappings,
from `EditorKit.*` to `Shin.EditorKit.*`. Pin the same version for all direct
references. Remove old references, restore and rebuild. Do not mix both IDs.

Keep C# imports, XAML namespaces, DLL names and `EditorKit-TypeScript` unchanged.
For example, reference `Shin.EditorKit.Wpf` in the project and keep
`clr-namespace:EditorKit.Wpf;assembly=EditorKit.Wpf` in XAML.
