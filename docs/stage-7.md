# Extending an editor

[Embedding](embedding.md) covers the first control. This guide uses an attached Avalonia
`CodeEditor view`. For WPF use `EditorKit.Wpf`, `System.Windows.Input.ModifierKeys` and WPF
brushes, and assign `LanguageServices` instead of `Language`. Both adapters compile
[the same command and request logic](../src/Shared). No toolkit types are required in Core
or a language package.

## Commands and appearance

```csharp
using Avalonia.Input;
using Avalonia.Media;
using EditorKit.Avalonia;
using EditorKit.Core;

static IDisposable Configure(CodeEditor view, Func<bool> showInspector)
{
    view.Keymap.Bind(Key.F4, KeyModifiers.None, EditorCommand.NextDiagnostic);
    view.AutoPairBrackets = true;
    view.Palette = EditorPalette.Dark with
    {
        Accent = Brushes.Turquoise,
        Tokens = EditorPalette.Dark.Tokens.SetItem(TokenKind.Type, Brushes.LightSkyBlue)
    };
    view.GutterMarker = (_, line) => line == 2 ? Brushes.Orange : null;
    return view.Keymap.Register(Key.F4, KeyModifiers.Shift, showInspector);
}
```

- Call on the UI thread. Keep the returned registration for the lifetime of the host action.
  Dispose it to remove the callback. Replacing a callback supersedes it; disposing the old
  registration cannot remove the new one. `Unbind` removes a built-in command assignment.
  Exact modifiers matter. Do not use AltGr combinations for text commands.
- Text composition, popup selection and snippet traversal take priority. A handler returns
  true to consume the gesture. Use `view.TryExecute(EditorCommand.Format)` for a toolbar or menu;
  true means accepted, **not** that asynchronous work has finished. Return focus to the target
  control first. See the [Playground menu](../samples/EditorKit.Playground/MainWindow.axaml.cs).
- `Palette = null` restores the view theme. Prefer immutable or frozen brushes, a monospaced
  `FontFamily` and a cheap marker lookup for visible zero-based lines. Invalidate the view after
  changing external marker state; never run queries in a paint callback.
- Pair insertion is opt-in for one caret, not paste or an IME commit. It can wrap selected text,
  step over a closer or backspace an empty pair. Matching scans up to 8,192 units and 128 levels,
  skipping classified strings/comments if analysis is available. It is not a parser.
- `SelectRectangle(anchor, active)` takes local points in device-independent pixels. Like
  Alt+Shift+drag it hit-tests real shaped visual rows, not fixed character columns or virtual spaces.

## Completion and fields

Order the fastest providers first. Both take the same snapshot, caret and host context:

```csharp
static void AddCatalog(CodeEditor view, EditorLanguage language, ICompletionProvider local)
{
    view.Language = language with
    {
        Completion = language.Completion is { } project
            ? new CompletionSources(local, project) : local
    };
}
```

The combined provider runs up to eight sources in sequence. The controls can display a local
list before the next provider finishes. Results keep source order and each provider's rank;
record-equal proposals are dropped, labels alone are not identities. The maximum is 256 items.
A full earlier source leaves no room for later ones. Keep expensive providers cancellable.
A source exception reports a failure and stops the sequence; it cannot authorize an edit.

A provider can offer an insertion with multiple fields:

```csharp
static CompletionItem Assignment(CompletionRequest request) =>
    new("Assignment", new TextSpan(request.Offset, 0), "name = value",
        Placeholder: new TextSpan(0, 4))
    {
        AdditionalStops = [new TextSpan(7, 5), new TextSpan(12, 0)]
    };
```

Offsets for up to 64 stops are **relative to the inserted text** in increasing order.
`AdditionalEdits` (up to 256) use **original document coordinates**, for example a needed import.
They must not overlap the main replacement or each other. Validate that a proposed import is
needed in that exact revision. A stale proposal, invalid text-element boundary or over-budget
batch applies nothing. Accepting the proposal is one undo unit. Further typing remains ordinary
editing. Tab and Shift+Tab move through fields. Escape leaves the snippet; moving out of the
field, a peer edit or history replay can end it. No linked mirrors or script evaluation.

## Formatting and fixes

Set `EditorLanguage.Formatter` to an `IEditorFormatter`. Shift+Alt+F requests the selection
or the whole document at one revision. Read `FormatRequest.GetText()`, honor the cancellation
token, tab width and newline, and return replacement text or null. The view rechecks the
document, selection and provider before applying. A formatter does not run on paste or save.
[JSON](stage-3.md) formats valid values without rewriting numbers, escapes or duplicate keys.
[C#](stage-5.md) needs a complete parseable fragment. No formatter is implicitly chosen for
SQL, projections or external servers.

Use `Diagnostic.Fix` for an unambiguous correction, `Diagnostic.Alternatives` for multiple
choices, or `EditorLanguage.CodeActions` for an on-demand request. Ctrl+. shows up to six
choices; use arrows and Enter or Escape. Local choices have priority. Only a user-selected
proposal changes the current editable buffer. [LSP proposals](lsp.md#optional-proposals)
require separate opt-in. Cross-document rename remains preview only.

## Reading large buffers

```csharp
static Task<EditorDocument> LoadAsync(TextReader reader, CancellationToken token) =>
    Task.Run(() => EditorDocument.ReadFrom(reader, 64 * 1024 * 1024, token), token);
```

The caller owns decoding, the reader, cancellation and the decision to attach the finished
document on the UI thread. Keep the reader alive until this task ends. This synchronous reader
checks cancellation **between** reads, not inside blocking I/O. It reads at most one UTF-16
unit beyond the supplied bound and throws on overflow, never returning a truncated document.
`TextSnapshot.CopyTo(offset, span)` and `WriteTo(writer)` avoid flattening for slices and export.
For very large files disable soft wrap and expensive language work. See the
[measurements](performance.md) and [native smoke](../samples/EditorKit.Playground/MainWindow.Large.cs).

## Before a public release

These contracts are in release candidate testing. Verify a clean revision and the same archives on all target OSes
using the [packaging checks](packaging.md). Run the [physical input matrix](stage-6.md#input-and-accessibility)
for keyboard editing, screen readers and display changes. Confirm render latency on target hardware,
inspect retained memory and language-server shutdown, and qualify an independent embedding host.
Local probes do not confer public release status.
