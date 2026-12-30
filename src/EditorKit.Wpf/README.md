# Shin EditorKit: WPF

Add a code editor to a Windows desktop app without pulling in Avalonia. Target `net10.0-windows` with `UseWPF` enabled.

## Get started

Reference `Shin.EditorKit.Wpf` in a Windows .NET 10 project. Create the view on your WPF UI thread with `UseWPF` enabled.

```csharp
using EditorKit.Core;
using EditorKit.Wpf;

var draft = new EditorDocument("mode: dark");
var editor = new CodeEditor
{
    Document = draft,
    ShowLineNumbers = true,
    WrapLines = true
};
```

Place the control in a Grid. For XAML use `clr-namespace:EditorKit.Wpf;assembly=EditorKit.Wpf`. Bind **LanguageServices** for code, not WPF's text culture property. Add `Shin.EditorKit.Json` for the completion shown below. Windows Forms can host the same control with ElementHost.

![WPF showing a suggested JSON value](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/wpf-completion.png)

[WPF, WinForms and accessibility](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/stage-6.md) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
