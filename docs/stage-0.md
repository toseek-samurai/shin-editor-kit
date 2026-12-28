# Stage 0: one document, two hosts

This records the initial prototype and its baseline. [Stage 1](stage-1.md) replaced the mutable line store and extended the smoke tests.

The experiment is whether an editor with its own text and input model can remain independent of the desktop toolkit. The portable solution builds on a .NET 10 SDK. The optional Windows proof lives in a separate project so a portable build does not need Windows targeting packs.

## Ownership

- [Core](../src/EditorKit.Core) has no package references. EditorDocument owns the logical lines, actual line separators, revision and bounded undo/redo. Each EditorSession owns directional selections and preferred columns. An edit publishes a range change; other sessions translate their positions. Detach a session by disposing it.
- [Avalonia](../src/EditorKit.Avalonia) owns glyph layout, selection rectangles, hit testing, focus, input, clipboard, IME preedit, a basic automation value provider and independent scroll offsets. It uses the platform text formatter. It does not embed another editor.
- [Playground](../samples/EditorKit.Playground) supplies fixtures, optional line-local highlighting, commands, themes, metrics and a standalone native probe.
- [WPF](../samples/EditorKit.WpfProbe) originally hosted two views with WPF TextFormatter. It proved that sharing the editing core does not require either Avalonia or a bridge. That prototype was replaced by the [Windows adapter](stage-6.md).
- [Comparison](../benchmarks/EditorKit.Comparison) is isolated from all production projects and the playground.

## Contracts to preserve

Positions are zero-based logical lines and UTF-16 columns, not pixels or Unicode scalar counts. Ranges are half-open. Keyboard movement and deletion step by text element. Visual hit testing uses the layout used for drawing. History is shared, bounded to 512 changes and 2,097,152 inserted plus removed UTF-16 units. A larger single edit drops the undo history. Save, file paths, remote services and persistence belong outside the control.

The stage-0 model is synchronous and single-writer. It uses indexed logical lines, promoting a long edited line to a mutable buffer. Adjacent keystrokes do not copy all subsequent rows. The view keeps visible layouts; single-line changes invalidate only their own row. Long lines use a horizontally bounded window. This window assumes approximately one monospace cell per UTF-16 unit outside the shaped slice. Very long mixed-direction text, tabs and wide glyphs need a better width index.

## Verification matrix

| Target | Check | Result on the initial prototype |
| --- | --- | --- |
| macOS arm64 | Release build, 14 core tests, native Avalonia smoke, comparison | Passed |
| Windows 11 x64 | Framework-dependent Avalonia and WPF probes on .NET Desktop Runtime 10 | Both exited successfully |
| Ubuntu 24.04 x64 via WSLg | Self-contained Linux build, X11 native Avalonia smoke | Passed with the two X11 libraries below; additional fonts fixed missing glyphs |

Windows and Linux binaries were cross-published on macOS. This does not establish that a fresh Windows or Linux checkout builds, or that all native display configurations work. The initial WPF smoke checked that both views painted, then replaced text and undid it from the other view. The [current Windows samples](stage-6.md) exercise the packaged control.

The Avalonia smoke checks edits and cross-view undo, document switching, routed keyboard input, IME preedit/commit separation, Cyrillic hit testing, independent zoom and scrolling, long-line horizontal navigation, bounded layouts, theme and split changes. At a 1024 by 640 window it retained 21 and 23 layouts in the two panes of the 100,000-line fixture. The PNG files are snapshots rendered from the window content, not captures of other desktop applications.

### WSLg notes

On the tested Ubuntu image the existing X11 setup already included Fontconfig, DejaVu Sans Mono, X11, Xext and the other basic desktop libraries. The missing additions were:

```sh
sudo apt install libice6 libsm6
# Optional for the multilingual sample:
sudo apt install fonts-noto-cjk fonts-noto-color-emoji
```

The first trial used temporary extractions. After installation of all four packages the smoke and the multilingual rendering check passed without custom library or font search paths. Run in a graphical WSLg session. A headless SSH shell may lack DISPLAY even when WSLg is running. The .NET 10 SDK is needed to build from source; the self-contained Linux binary does not need a system .NET runtime.

## Initial measurements

One local macOS arm64 Release run. Ten warm-up pairs followed by 100 insert/remove pairs at a fixed midpoint. Units refer to **one pair**, not a frame. Positions are precomputed, each editor maintains undo, and final text equality is checked. This is a narrow diagnostic, not proof of general performance or memory safety.

| Corpus | EditorKit median | AvaloniaEdit median | EditorKit allocated per pair |
| --- | ---: | ---: | ---: |
| 32 short lines | 0.5 us | 2.0 us | 576 B |
| 100,000 short lines | 0.5 us | 5.5 us | 576 B |
| One 1 MiB ASCII line | 32.9 us | 2.2 us | 400 B |

An early version copied the entire long line, allocating about 6 MiB per pair. Removing that copy helped, but the long-line case is still slower than the baseline. The measurement excludes opening, first-buffer promotion, rendering, complex Unicode, retained history size and cursor lookup. The inspector's draw time is CPU work in Render, not input-to-frame latency. Managed memory is a process-wide estimate, not live document size.

## Before committing to a public API

1. Try actual platform IMEs, dead keys, clipboard shortcuts, mouse capture, VoiceOver/Narrator, multiple DPI settings and display changes. The synthetic tests do not certify them. Verify independent Windows and Linux builds and ordinary Linux desktop sessions outside WSL.
2. Compare newline insertion near the start of a large document, random edits, a long Unicode line, cold opens, memory after repeated closes and real frame times. Decide on a persistent indexed buffer using these results. Preserve the string-model oracle.
3. Introduce immutable snapshots, grouped edit transactions, explicit anchor affinity and save points before asynchronous providers. Keep providers out of UI and do not let stale results cross document revisions.
4. Add the language SDK and contextual completion, then multi-language projections, diagnostics and optional LSP/Roslyn integrations. Current sample colors do not parse or execute code.
5. Before a package release: review dependency and asset notices and run the [cross-platform matrix and consumer checks](packaging.md). The source uses [Apache-2.0](../LICENSE). No package publishing is configured.
