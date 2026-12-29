# Stage 6: native Windows hosts

The [WPF control](../src/EditorKit.Wpf) targets `net10.0-windows` and references only
EditorKit.Core and the Windows Desktop framework. The portable solution does not require
the Windows targeting pack. Open [EditorKit.Windows.slnx](../EditorKit.Windows.slnx) to work
on the Windows control and samples. Use an interactive Windows desktop to run them.

![WPF editor with two views of a JSON document and a suggested value](wpf-completion.png)

## Embed in WPF

Build the local packages first. From the repository root:

```sh
dotnet pack EditorKit.Windows.slnx -c Release
```

Use the [local feed](stage-2.md#install-locally) in a separate application. A minimal project:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="EditorKit.Wpf" Version="0.2.0-beta.16" />
    <PackageReference Include="EditorKit.Json" Version="0.2.0-beta.16" />
  </ItemGroup>
</Project>
```

Place the control in a size-constrained panel such as a Grid. It has its own scrollbars.

```xml
<kit:CodeEditor xmlns:kit="clr-namespace:EditorKit.Wpf;assembly=EditorKit.Wpf"
                Document="{Binding Buffer}" LanguageServices="{Binding Services}"
                ShowLineNumbers="True" WrapLines="True" IsDarkTheme="True"
                FontSize="16" TabSize="2" AutomationProperties.Name="Settings" />
```

Set the window's data context to an instance of this class:

```csharp
using EditorKit.Core;
using EditorKit.Json;

public sealed class SettingsModel
{
    public EditorDocument Buffer { get; } = new("""{"mode":"dark"}""");
    public EditorLanguage Services { get; } = JsonLanguage.Create("""
        {"type":"object","properties":{"mode":{"enum":["dark","light","system"]}}}
        """);
}
```

Omit the JSON package and `LanguageServices` for plain text. WPF already defines
`FrameworkElement.Language` for text culture; the editor uses **LanguageServices** for code.
Avalonia uses **Language**. Both accept exactly the same `EditorLanguage` instances.

- Mutate a shared document only on its owning UI thread. Bind a second control to the same
  object, or pin a snapshot with `EditorDocument.ReadOnly(buffer.Snapshot)`. Do not mirror text
  through a second string property. Hosts own persistence and decide when to call `MarkSaved`.
- Set selections and `Matches` after Loaded. Each view has its own selection set, scroll offsets,
  layout cache and folds. Unloaded drops the session, pending results, diagnostics subscriptions
  and text formatter. Reattaching creates a new session; store view state separately if required.
- Use `AnalysisChanged`, `LanguageFailed` and `NavigationRequested`. Only navigate to a registered,
  authorized target whose snapshot still matches. The host owns external services, lifetimes and
  rename approval. See [LSP](lsp.md) and [local SQL and C#](stage-5.md).
- Native commands include selection by drag or double click, Alt+click for additional carets,
  Shift+Alt+I for line ends, Ctrl+D for duplication, Tab/Shift+Tab, clipboard shortcuts and shared
  undo/redo. Escape dismisses a popup before clearing secondary ranges. Assign revision-matched
  `SearchResults` and use `SelectMatch` or `SelectAllMatches` for host-driven search.
- Ctrl+Space opens suggestions. Up/Down selects a proposal, Enter/Tab accepts it. F1 shows
  documentation, F8/Shift+F8 visits diagnostics, Ctrl+. offers a correction, Ctrl+M toggles a fold.
  F12/Shift+F12 and Ctrl+Shift+Space require a navigation or signature provider.
- Alt+Shift+drag or `SelectRectangle` selects a column using shaped visual rows in both native views. The Playground Find and Rename panels belong to the Avalonia sample.
  Use the shared search and proposal interfaces from a host.

![WPF selection in a second independent view](wpf-views.png)

## Input and accessibility

Both controls expose `IsComposing`. Leave navigation and editor shortcuts to the input
method while it is true. Tentative text is painted at the primary caret. It does not
enter history, language requests, the automation value or a second pane. Committing
uses one session insertion across the current carets; the usual edit limits apply.

- **Avalonia:** the IME receives the relative selection and current paragraph only
  for one same-line range on a writable line of at most 4,096 UTF-16 units. Otherwise
  the surrounding text is empty. The composition cursor follows font and scale changes.
  Replacing a document replaces its input client. A peer edit resets an active composition.
  The automation peer implements Value. There is no WPF Text pattern in this adapter.
- **WPF:** the control observes [TextComposition](https://learn.microsoft.com/en-us/dotnet/api/system.windows.input.textcomposition)
  start/update events and paints the preedit supplied by the IME. It leaves ordinary
  automatic completion and dead-key processing to WPF. The overlay shows the insertion
  mark at the end of the supplied composition. The system owns its candidate window.
  After a focus, selection or document change, late events from an abandoned composition
  are ignored. The host owns the DPI awareness of its process.
- **Windows UI Automation:** the WPF peer supports Value and the
  [Text and TextRange patterns](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-implementingtextandtextrange).
  Use Text for bounded reads, hit tests in screen coordinates, visible ranges,
  noncontiguous selections, search and scrolling. Ranges track changes by weak registration;
  replacing or unloading the document invalidates them. Reacquire them after
  `ElementNotAvailableException`. Character motion respects graphemes and CRLF. Word
  uses editor word boundaries, Line uses visual rows and Paragraph uses logical lines.
  Format falls back to Word, Page to Document. Attributes cover read-only state,
  font family and size, not syntax coloring. TextPattern2 is not implemented.
  Value and an unbounded document-range read can return the entire buffer.

The [input smoke](../samples/EditorKit.WpfProbe/Smoke.Input.cs) drives synthetic routed
events and temporarily sets the test visual root to 100%, 125%, 150% and 200%, then
restores it. It does not change the OS display settings. The [automation smoke](../samples/EditorKit.WpfProbe/Smoke.Automation.cs)
checks ranges directly and also reads the sample through a Windows AutomationElement
client on an MTA thread. It inspects only the sample window. Neither test is a
screen-reader or hardware certification.

Before a release, record the OS, input method, display scales and actual result:

1. Use a Japanese or Chinese IME in both controls. Convert a candidate at the right
   viewport edge, cancel and retry. Verify one Undo, including with multiple carets.
   Repeat with a dead key, AltGr and a switch to a pinned pane during composition.
2. With Narrator on WPF and VoiceOver on Avalonia, check the accessible name, focus,
   selected text, read-only state and diagnostics. Record unsupported actions separately.
3. Move a wrapped document between physical displays at different scales. Check the
   candidate position, pointer selection and caret alignment. Repeat with OS high contrast.

## Embed in WinForms

The [WinForms example](../samples/EditorKit.WinForms/Program.cs) uses two different hosts to
exercise one document on one STA thread. An application can choose **one**. There is no third
editor implementation or EditorKit.WinForms package.

**WPF-only application path.** Enable `UseWindowsForms` and `UseWPF`, reference EditorKit.Wpf,
then add the control to a form through Microsoft's [ElementHost](https://learn.microsoft.com/en-us/dotnet/api/system.windows.forms.integration.elementhost).
No Avalonia bootstrap is needed for this path.

```csharp
var editor = new EditorKit.Wpf.CodeEditor { Document = buffer, LanguageServices = services };
Controls.Add(new System.Windows.Forms.Integration.ElementHost
{
    Dock = System.Windows.Forms.DockStyle.Fill, Child = editor
});
```

**Avalonia path.** Reference EditorKit.Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent and
Avalonia.Win32.Interoperability at the matching Avalonia version. Enable `UseWindowsForms`.
Initialize Avalonia once before starting the WinForms message loop, then use
[WinFormsAvaloniaControlHost](https://docs.avaloniaui.net/docs/platform-specific-guides/windows).
See the sample for the exact imports. Do not start a second desktop event loop.

```csharp
AppBuilder.Configure<Avalonia.Application>().UsePlatformDetect().SetupWithoutStarting();
Avalonia.Application.Current!.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
// In the form constructor:
Controls.Add(new Avalonia.Win32.Interoperability.WinFormsAvaloniaControlHost
{
    Dock = System.Windows.Forms.DockStyle.Fill,
    Content = new EditorKit.Avalonia.CodeEditor { Document = buffer, Language = services }
});
```

## Architecture

The [shared view code](../src/Shared) is compiled into both adapters, not shipped as another
dependency. It maps logical lines to wrapped and folded rows, bounds very long line slices,
coalesces language work, checks reports against the current snapshot and resolves symbol
targets. The two native formatters provide cell width and non-ASCII wrap breaks.
WPF uses [TextFormatter](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/advanced-text-formatting)
for drawing and hit testing. The adapters still own input, clipboard, popup placement and UI
automation. Outside a shaped slice, long-line horizontal positions use an approximate monospace
width. Full bidi, wide glyph and tab geometry on very long lines needs further qualification.

## Verification and compatibility

```powershell
dotnet build EditorKit.Windows.slnx -c Release
dotnet run --project samples/EditorKit.WpfProbe -c Release --no-build -- --smoke
dotnet run --project samples/EditorKit.WinForms -c Release --no-build -- --smoke
```

Without `--smoke` each example stays open. The [WPF smoke](../samples/EditorKit.WpfProbe/Smoke.cs)
uses routed input, two views, quick fixes, completion, automation, folding, a 1 MiB line,
100,000 rows and a delayed analyzer across detach/reattach. It cycles 100 transient views against
one live document and checks the number still reachable after collection. This is a retention
check, not a guarantee about the native heap or total process memory. It renders only its synthetic
window contents into `artifacts/smoke`. The WinForms smoke edits in both toolkits and checks
cross-view history. These are not system keyboard or assistive technology certification.

Packing enables [SDK package validation](https://learn.microsoft.com/en-us/dotnet/fundamentals/apicompat/package-validation/baseline-version-validator)
and checks parameter names. For a baseline comparison supply the **previous** trusted
packages. These examples use the preview.13 packages retained in a separate `artifacts/verified-0.1.0-preview.13` folder. Use a different folder for new builds.
Use a fresh intermediate directory per comparison so incremental outputs cannot mask a change.

```sh
dotnet pack EditorKit.slnx -c Release -p:PackageValidationBaselineVersion=0.1.0-preview.13 --source ./artifacts/verified-0.1.0-preview.13 --source "$HOME/.nuget/packages" --artifacts-path ./artifacts/check-portable-beta
dotnet pack EditorKit.Windows.slnx -c Release -p:PackageValidationBaselineVersion=0.1.0-preview.13 --source ./artifacts/verified-0.1.0-preview.13 --source "$HOME/.nuget/packages" --artifacts-path ./artifacts/check-windows-beta
```

A clean checkout does not contain baseline binaries. This offline command also needs all
external packages restored to the local cache. Do not use an unknown feed for an
unpublished baseline. Ordinary builds and tests do not require old packages. The first
WPF baseline is preview.10. Validate both solutions to include WPF as well as the portable libraries.
Before release, also [test consumers from fresh caches](packaging.md) and check behavioral changes. Validation
does not promise source or runtime stability. This prerelease does not establish a 1.0 contract.
