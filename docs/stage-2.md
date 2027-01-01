# The embeddable control

## Install from NuGet

Start with the [quickstart](package.md) or add this reference to a .NET 10
Avalonia 12.1.4 desktop project. Shin.EditorKit.Core is transitive.

```xml
<PackageReference Include="Shin.EditorKit.Avalonia" Version="[1.0.0-rc.12]" />
```

## Install locally

Only use this route for development builds. From the checkout root, run:

```sh
dotnet pack EditorKit.slnx -c Release
```

Add a file named `NuGet.Config` to the consumer directory. Replace the example
path with the absolute path to the local build. Sources are local to this project.
The specific mapping keeps these development builds on the local feed.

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

Use a fresh packages directory to avoid reusing a public build with the same version.
Do not add project references or copy DLLs into the consumer.

For an automated install from an isolated feed, use the [package checks](packaging.md).

## What belongs where

- The [core search API](../src/EditorKit.Core/SearchResults.cs) operates on a single immutable snapshot. Matching is literal, ordinal, case-insensitive by default, non-overlapping and optionally whole-word. A match cannot bisect a grapheme or CRLF. Overlapping input windows let a match cross storage boundaries without flattening the document.
- For regex use `SearchResults.FindPattern` on a worker. The Playground exposes it as `.*`. The .NET non-backtracking engine uses multiline, culture-invariant matching. Unsupported patterns (e.g. lookaround), timeouts and exceeded limits are errors, not empty results. The limits are 1,024 pattern units, 4,194,304 document units, 250 ms per match and 100,000 hits. The pattern search materializes the document, skips zero-width and partial text-element matches, and replaces with **literal** text, not capture expansion.
- The results keep one offset per hit, plus lengths for patterns. Use `LengthAt` instead of the query length and `FirstIntersecting` for a viewport. The host can navigate using `FirstAtOrAfter`, display `Count` and convert a hit to a range using the indexer. Search on a worker, then check that the request, target view and snapshot are still current before setting `CodeEditor.Matches`. The control discards highlights on a document edit. A stale or read-only replacement is rejected by the core as well.
- Call `Replace` or `ReplaceAll` with the corresponding live document. Check `FitsHistory` first. The conservative limit includes all removed and inserted UTF-16 units, even if some replacements would be identical. A replacement exceeding the undo budget is refused rather than silently clearing history. A non-empty batch is one history entry.
- The [Avalonia control](../src/EditorKit.Avalonia/CodeEditor.cs) draws the visible portions of matches, selections and the caret. The [Playground find bar](../samples/EditorKit.Playground/MainWindow.Find.cs) owns debouncing, cancellation, query options, commands and feedback. It is an example host, not a required component of the control.

## Commands and visual lines

| Action | macOS | Windows / Linux |
| --- | --- | --- |
| Find / replace in Playground | Cmd+F / Cmd+Option+F | Ctrl+F / Ctrl+H |
| Next / previous with Find open | F3 / Shift+F3 or Cmd+G / Cmd+Shift+G | F3 / Shift+F3 or Ctrl+G / Ctrl+Shift+G |
| Duplicate selection or line | Cmd+D | Ctrl+D |
| Move or delete by word | Option + arrows, Backspace or Delete | Ctrl + arrows, Backspace or Delete |
| Indent / outdent or next / previous snippet field | Tab / Shift+Tab | Tab / Shift+Tab |
| Format selection or document if supported | Option+Shift+F | Alt+Shift+F |

[Command bindings, menus, bracket pairs and palettes](stage-7.md) are view-local.

Enter in Find advances, Shift+Enter goes back, Enter in Replace replaces the selected hit and advances, and Escape closes the bar. Enter in code preserves leading indentation. Hold Shift to extend a selection during movement.

Each control has separate `WrapLines`, `ShowLineNumbers` and `TabSize` properties. `TabSize` controls inserted spaces, not the shaping of existing tab characters. The [visual index](../src/Shared/VisualLines.cs) maps each logical line to screen rows. Continuations have no repeated line numbers. Home, End, arrows, page movement, pointing and scrolling use the same mapping. The document and undo log never contain soft breaks.

Ordinary ASCII rows prefer spaces, with a fixed column fallback for unbroken text. Very long ASCII lines use column arithmetic; only on-screen rows are shaped. Tabs and non-ASCII text use the platform formatter to determine breaks. Reflow still has a cost: changing the width of a large wrapped document can rebuild its row index. Highly repetitive queries retain many offsets, and bulk replacement runs on the writer. The no-wrap minified path still estimates the width of off-screen mixed-width text.

## Multiple selections

| Action | macOS | Windows / Linux |
| --- | --- | --- |
| Toggle another caret or add a range | Option+click or drag | Alt+click or drag |
| Column selection | Option+Shift+drag | Alt+Shift+drag |
| Add a caret one visual row above / below | Cmd+Option+Up / Down | Ctrl+Alt+Up / Down |
| Split selected lines at their ends | Option+Shift+I | Alt+Shift+I |
| Select word, then next literal occurrence | Ctrl+G | Alt+J |
| Select all literal occurrences | Cmd+Shift+L | Ctrl+Shift+L |
| Retain only the primary range | Escape | Escape |

Plain click or `Select` replaces the whole set. Shift extends ranges during keyboard navigation.
Column selection uses shaped visual rows, with no virtual spaces beyond line ends. An open popup
or the Playground Find bar consumes Escape first. A second Escape collapses the remaining range.
A desktop window manager may intercept Alt+mouse or Ctrl+Alt+arrow combinations.

- Next occurrence uses exact case and wraps past occupied ranges. Use Find for case and word options;
  its select-all button converts those actual matches, closes Find and focuses the editor. This is literal selection, not symbol rename.
- Coincident carets and overlapping ranges merge. Two adjacent, nonempty matches stay distinct.
  The primary range follows the newly added selection. The limit is 10,000 ranges per view.
  Oversized search results and line splits are not partially applied. Use Replace All for larger search jobs.
- Typing, Enter, deletion, indentation, duplication and paste use one transaction per command. Undo/redo
  restores the author's multi-selection even when invoked in another pane. The other pane never inherits those ranges.
  Tab advances empty carets to individual stops, or indents each touched line once when text is selected.
  Duplicate copies the selected ranges, or each distinct caret line if none contains a selection.
- Copy joins nonempty ranges in document order using the document line ending. Paste distributes exactly one line
  per range if counts agree (a trailing separator yields an empty last line); otherwise it repeats the entire payload.
  Plain text cannot preserve arbitrary multiline selection boundaries. Use [TryInsertEach](embedding.md#multiple-selections) for that.
  Multi-edits beyond the [undo budget](stage-1.md) are rejected as a unit.
- IME preedit stays at the primary cursor; committed text goes to all carets.
  Completions and quick fixes require one range. A folded block opens if a new caret is inside it;
  folding cannot hide a secondary caret. A pinned pane can select and copy, but cannot edit.

![Multiple ranges in the left pane with the original revision pinned on the right](multi-select.png)

## Evidence and limits

The Release suite includes literal matches across chunks, word boundaries, Unicode, cancellation, stale edits, read-only snapshots, undo limits and editing commands. The desktop smoke exercises both panes, pinning, case-independent search, replacing one or all matches, switching panes during a search, continuation navigation, IME cursor offsets, 100,000 logical lines and a 1 MiB single line. It saves synthetic frames under `artifacts/smoke`.

The Avalonia smoke ran on macOS arm64, Windows x64 and Ubuntu x64 through WSLg. See the [Windows adapter](stage-6.md) for current WPF coverage. An isolated consumer restored from the local packages, selected a match, replaced it and undid the change on macOS and Windows. Windows and Linux binaries were cross-built on macOS. Synthetic IME events do not certify real keyboard layouts, accessibility software or native candidate windows. The next layer is the language SDK, not code execution.
