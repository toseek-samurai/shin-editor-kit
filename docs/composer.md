# Rich message input

**RC.7 candidate.** Use matching Shin.EditorKit.Avalonia and Shin.EditorKit.Markdown packages.
The Avalonia control has no Markdown or network dependency. It hosts a multiline native
TextBox; the model in Core is independent of the UI. Hosts can store runs instead of Markdown.

```csharp
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Markdown;

var box = new MessageComposer { MaxHeight = 144, FontSize = 14, LineHeight = 21 };
box.LoadMessage(MessageMarkdown.Parse("Send **today**"));
string draft = MessageMarkdown.Write(box.Message);
box.MessageChanged += (_, _) => draft = MessageMarkdown.Write(box.Message);
box.FormatChanged += (_, _) => boldButton.Classes.Set("active",
    box.CurrentStyle.Marks.HasFlag(MessageMark.Bold));
boldButton.Click += (_, _) => { box.Toggle(MessageMark.Bold); box.Focus(); };
```

- The caret and selection use visible UTF-16 positions, never offsets into serialized
  Markdown. Use `SelectRange` and `ReplaceSelection` for completion or mentions.
- A mark without a selection applies to the next insertion. Quote acts on lines.
  Ctrl/Cmd+B and I toggle emphasis. Ctrl/Cmd+Z, Shift+Z with the same modifier,
  and Ctrl/Cmd+Y use a bounded, 64-step history shared by formatting and typing.
  Use `UndoMessage` and `RedoMessage` for toolbar commands, not TextBox.Undo.
- `LoadMessage` replaces the document silently and clears history. Call it when
  the conversation, owner or edited item changes, even for identical drafts.
  Do not reassign the Text property from MessageChanged. Text is visible text only.
- Enter inserts a newline. A chat host may intercept it in the tunnel after
  checking `IsComposing` and any active suggestion list. Sending, validation,
  keyboard shortcuts for a URL dialog and message length policy belong to the host.
- `SetLink` accepts an absolute HTTP(S) URL without embedded credentials. It
  uses the selected text, or inserts the address. Pass null to unlink a selection.
  Rendering never navigates or resolves external resources.
- `MessageMarkdown` handles a deliberately small message dialect: strong, italic,
  inline code, quotes and links. Fenced blocks are imported as code lines.
  Formatting uses visible text, not a live source parser. Clipboard text is plain.
  Store original source separately if exact Markdown spelling matters. This is not
  a full CommonMark, HTML or rich clipboard engine.

Run the native Playground with `--smoke` to exercise typing, marks, history,
link validation and layout. The smoke writes `composer.png` under `artifacts/smoke`.
