# Editor and language performance

Run from the repository root with a .NET 10 SDK:

```sh
dotnet run --project benchmarks/EditorKit.Comparison -c Release -- --language
```

This probe uses the synchronous local JSON adapter. Each operation runs ten warm-ups followed by 100 timed iterations on one thread. The two views are simulated sequentially with the same adapter and immutable revision. The fixture verifies the result counts. Times exclude UI scheduling, the analysis debounce, native rendering and display latency. Allocations are managed bytes on the calling thread divided by iterations, **not** retained heap, RSS or bytes per second. The probe is not valid for asynchronous remote providers.

## Local observations

macOS arm64, .NET 10, Release. Large input: 8,000 objects, 264,002 UTF-16 units. The before and after runs used the same fixture. The third operation was added after optimization. Numbers are observations, not cross-platform budgets.

| Operation | Before p95 | After p95 | Allocated before | Allocated after |
| --- | ---: | ---: | ---: | ---: |
| Same-width edit near the end, analyze twice, request completion | 12.39 ms | 7.13 ms | 19,551,081 B | 1,812,345 B |
| Repeat completion on the current revision | 1.58 ms | 0.124 ms | 3,675,702 B | 784 B |
| Insert in the middle, analyze, delete, analyze | not measured | 10.30 ms | not measured | 5,542,671 B |

The small input (32 objects, 1,058 units) took 0.064 ms p95 and 13,991 B for the first operation after optimization. The process's managed heap after forced collection at the end of the large run was 11.63 MiB with the document, undo history and provider still alive. This is a single retained-heap observation, not a leak test. Do not compare it to the per-iteration allocation columns.

## What the optimization actually does

- A JSON adapter remembers the most recently requested snapshot by identity. Two views may share it. Requests on different documents can evict one another but cannot share results by version number. A previous revision is explicitly removed even when undo keeps that snapshot alive. A weak key allows a closed document to be collected.
- For documents of at least 4,096 units, reuse lexical data only if the old and new text outside one line are identical and both versions of the line fit the 4,096-unit limit. Lexical state resets at CR/LF. Reuse positions only when token shapes still agree. Otherwise update offsets or use a full scan. Pooled temporary buffers contain positions and token kinds, not the document.
- Each changed revision still materializes a full string and validates the entire JSON structure. Completion still walks the lexical prefix to find the active schema. Length-changing edits may copy the whole token array. Full incremental semantic analysis is not claimed.
- [Adapter tests](../tests/EditorKit.Tests/LanguageAdapterTests.cs) compare changed snapshots with fresh adapters, exercise concurrent requests, and check that an old result is collectible while the test explicitly pins its snapshot and the edit remains undoable. The closed-document check includes a diagnostic pointing back to its snapshot through a quick fix.

The [native Playground smoke](../samples/EditorKit.Playground/MainWindow.LanguageSmoke.cs) checks UI behavior separately. Its 100k-line and long-line samples exercise layout virtualization, not JSON performance. Measure input-to-frame latency and native allocations on target hardware before committing to a frame budget.

## Markdown with embedded JSON

Run `dotnet run --project benchmarks/EditorKit.Comparison -c Release -- --injections`. The same work is performed inside a Markdown fence, including parsing the host, mapping child results and validating edits. The first implementation and the shared revision implementation were compared on the same 8,000-object fixture (264,024 UTF-16 units).

| Operation | Initial allocations | Final allocations | Observed final p95 |
| --- | ---: | ---: | ---: |
| Same-width edit, two analyses, completion | 11,309,150 B | 3,770,704 B | 27.38 ms |
| Repeat completion without an edit | 1,800 B | 1,380 B | 0.30 ms |

The adapter shares successful analysis across panes and merges ordered color spans directly. It still parses the full Markdown host for each changed revision. The large edit p95 ranged from 17.42 to 27.38 ms in the last two optimized runs under varying machine load. The initial p95 was 15.70 ms; reduced allocation does not establish lower latency. This is not an input-to-frame measurement.

## Multiple carets

Run `dotnet run --project benchmarks/EditorKit.Comparison -c Release -- --selections`.
On macOS arm64, .NET 10 Release, two Core sessions hold equally many carets across 100,000 lines.
Each timed iteration inserts one character at every caret, verifies the peer positions and undoes the edit.
Ten warm-ups precede 100 timed pairs. The heap experiment then alternates typing and Backspace for 160
commands **without** undo, collecting before and after. Each scale has a separate fixture.

| Carets per view | Median insert + undo | p95 | Heap delta before | Heap delta after | Undo depth |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 0.0023 ms | 0.0036 ms | 0.71 MiB | 0.72 MiB | 160 |
| 100 | 0.44 ms | 0.55 ms | 49.70 MiB | 3.76 MiB | 160 |
| 1,000 | 1.88 ms | 4.80 ms | 380.52 MiB | 14.99 MiB | 131 |
| 10,000 | 12.33 ms | 16.95 ms | 110.67 MiB | 10.54 MiB | 13 |

Before and after refer to root history versus compact multi-edit history at identical depth.
The range budget shortens history sooner at 10,000 carets. Compact replay costs CPU and temporary
allocations: at 10,000 carets median pair time was 9.28 ms before, with 6.00 MB allocated per pair,
versus 12.33 ms and 10.59 MB after. Heap deltas are process-wide managed observations, not allocation
rates, peak working set or a guarantee against leaks.

The [native smoke](../samples/EditorKit.Playground/MainWindow.SelectionSmoke.cs) also exercised 10,000
carets on the 100k-line sample. At the tested window size the active control retained 28 layouts on
macOS arm64, Windows x64 and Ubuntu x64 via WSLg. The latter two ran binaries cross-built on macOS.
Routed input and a synthetic composition do not certify OS shortcuts, real IMEs or display latency.

## Inline diagnostics

[DiagnosticIndex](../src/EditorKit.Core/DiagnosticIndex.cs) is built once per nonempty analysis
on the worker. Source-ordered input takes two linear passes and one extra integer per problem.
The prefix maximum of covered offsets finds the first possible intersection by binary search.
Subsequent spans still need testing, especially when a long diagnostic encloses many others.
The shaped message is retained and disposed with its visible row.

The [native smoke](../samples/EditorKit.Playground/MainWindow.DiagnosticSmoke.cs) supplies
100,000 synthetic diagnostics across 100,000 logical lines and jumps to the last item.
At the tested viewport all three platforms retained 27 row layouts. Single CPU draw samples
were 2.83 ms on macOS arm64, 3.56 ms on Windows x64 and 2.44 ms in Ubuntu x64 through WSLg.
These are observations after analysis, not percentiles, wall-clock input latency or a CI threshold.
The smoke uses routed input and opens its window without requesting desktop activation.

## Desktop endurance

```sh
dotnet run --project samples/EditorKit.Playground -c Release -- --soak-seconds 600
```

The [native Avalonia workload](../samples/EditorKit.Playground/MainWindow.Soak.cs) accepts
10-1,800 seconds, uses an active desktop, and exits automatically. It uses synthetic data
without a language server or system clipboard. Each cycle scrolls two views of 100,000
lines independently, types into one and undoes in its peer, switches to JSON, pins a
revision during IME input, then hit-tests a 1 MiB line. The first 100 measured cycles
also replace a temporary buffer and keep only a weak reference to it.

One macOS arm64 Release run during preview.11 development: three warm-up cycles, 600.1 s
measured, 1,056 cycles, 13,728 edits excluding undo. The p95 of the 12,672 single-character
routed input calls was **0.725 ms**. It excludes IME input, asynchronous analysis, rendering
and presentation. This is not input-to-screen latency. At most 63 row layouts were observed
across both views. These are observations for one viewport, not universal thresholds.

| Measurement | After warm-up | Highest sample | End |
| --- | ---: | ---: | ---: |
| Managed after a requested collection | 49.2 MiB | 50.5 MiB | 49.3 MiB |
| Process working set | 250.3 MiB | 260.0 MiB | 160.7 MiB |

Reports are sampled approximately once per minute. The process includes the Playground,
retained synthetic samples and measurement buffers. None of the 100 replaced documents
was reachable at the end. The check is not a native heap profiler or proof of zero leaks.
On Windows, the [WPF lifetime check](../samples/EditorKit.WpfProbe/Smoke.cs) separately
keeps one document alive while removing 100 transient views.
