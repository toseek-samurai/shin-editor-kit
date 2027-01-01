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

### Subsequent endurance checks

macOS arm64, Release. The longer control used the previous build. The development
check used the new command and rendering code before the separate streaming input probe.
These historical checks reported GC.GetTotalMemory after collection. They are different
durations, not an A/B comparison, and use a different metric than the updated probes below.

| Local build | Time | Cycles | Edits | Input p95 | Heap warm / end | Working set warm / end | Live replaced documents |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| preview.12 | 1,800.6 s | 3,072 | 39,936 | 1.351 ms | 49.2 / 49.7 MiB | 250.2 / 174.2 MiB | 0 / 100 |
| preview.13 development | 300.6 s | 532 | 6,916 | 0.572 ms | 49.4 / 49.4 MiB | 251.1 / 217.9 MiB | 0 / 100 |

The final local preview.13 build ran a shorter cross-check with `--soak-seconds 90` and
the occupied-heap metric below. It completed 157 cycles and 2,041 edits in 90.5 s, with
1.214 ms input p95, 63 peak row layouts and zero of 100 replaced documents alive.
Occupied managed memory was 22.5 MiB after warm-up and at the end. RSS went from
247.0 to 263.1 MiB.

The subsequent **30-minute** macOS arm64 run used the same Release editor code before
the local beta version change. Run with `--soak-seconds 1800`. It finished in 1,800.2 s:
3,213 cycles, 41,769 edits, input p95 0.545 ms, at most 63 cached rows across two
views. All 100 closed document references were dead at the first minute and at the end.
Occupied heap after collection: 22.5 MiB warm, 23.0 MiB maximum sampled, 23.0 MiB final.
RSS: 243.3 MiB warm, 271.4 MiB maximum sampled, 185.6 MiB final. This was an editor
workload, not a long run of an embedding application or an external language server.

### Published RC.5

On macOS arm64, a Release build of the Playground at `22cd59b` referenced the
published `Shin.EditorKit.*` libraries at `1.0.0-rc.5` instead of library projects.
Orbit stayed a host sample. With `--soak-seconds 180`, it completed 317 cycles and
4,121 edits in 180.1 s. Routed input p95 was 0.208 ms, with at most 63 retained
row layouts across both views. All 100 replaced documents were collectible at
the first minute and remained so. Occupied managed memory after collection was
22.6 MiB at warm-up, both samples and the end. RSS went from 253.6 to 238.5 MiB.
This short synthetic run does not measure presentation latency or establish the
memory behavior of a long-running host.

## TypeScript service endurance

From the matching checkout, use a [verified candidate](packaging.md#api-baseline)
with its runtime. For a downloaded CI artifact replace the directory below
with the extracted folder containing `SHA256SUMS`. Do not repack it.

```sh
dotnet run --project eng/Packages -c Release -- verify artifacts/rc.12 --soak-seconds 1800 --with-typescript
```

This adds an isolated [console consumer](../benchmarks/EditorKit.TypeScriptSoak)
after the ordinary tests and desktop smokes. It restores Core, JavaScript and
the runtime from that candidate and checks their package hashes. Use 1-7,200
active seconds, plus 30-40 seconds to check idle exit. The long run is opt-in.

Each cycle changes a field to one from a different contract, verifies the
diagnostic offset, undoes the edit and checks completion against the current
contract. The next cycle exchanges the two names. Every tenth cycle cancels
a queued request; every twentieth also infers the output. No script executes.

Read minute samples separately: `cycleP95ms` covers the sequence of operations,
not a single keypress, UI latency or the 75 ms pause. `live` counts recent
document objects after forced collection; `snapshots` counts the corresponding
edited revisions passed to the checker. The probe allows one of each to
remain alive while unwinding the last request. `managed` is
occupied managed heap; `host`, `node` and `tsc` are separate working sets in
MiB. Do not sum them as unique physical memory. Inspect the trend, not just
the last sample. The probe checks that both private workers disappear after
inactivity, handle another cycle after restart and exit on disposal.

## Large files

```sh
dotnet run --project samples/EditorKit.Playground -c Release -- --large-smoke
```

The [streaming probe](../samples/EditorKit.Playground/MainWindow.Large.cs) generates repeated
mixed-script lines with tabs and LF, 128 bytes per line if encoded as UTF-8. It reads decoded
characters from a synthetic reader, not the disk. Each size gets two independent Avalonia
viewports with wrapping and language analysis off. After five warm-up iterations it records
100 routed edits at different lines. The peer undoes each edit and checks the saved state.
Each buffer must be collectible after detaching both views.

Release development runs on macOS arm64, Windows 11 x64 and Ubuntu x64 via WSLg.
Windows and WSLg ran on the same PC, with different display paths. Durations are in milliseconds;
memory is in MiB. This is not a platform ranking.

| Host | UTF-8 equivalent | Lines | Build | First draw | Handler p95 | Draw p95 | Draw > 32 ms | Heap delta with two views | RSS |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| macOS | 1 MiB | 8,193 | 1.80 | 35.68 | 0.371 | 17.36 | 0 | 5.4 | 204.6 |
| macOS | 10 MiB | 81,921 | 30.39 | 9.77 | 0.245 | 9.63 | 0 | 23.2 | 227.4 |
| macOS | 50 MiB | 409,601 | 78.58 | 2.42 | 0.137 | 10.13 | 0 | 114.0 | 323.4 |
| Windows | 1 MiB | 8,193 | 1.90 | 45.20 | 0.920 | 28.64 | 0 | 5.1 | 168.0 |
| Windows | 10 MiB | 81,921 | 26.20 | 15.02 | 0.978 | 21.25 | 0 | 23.2 | 184.8 |
| Windows | 50 MiB | 409,601 | 225.52 | 3.45 | 0.244 | 6.48 | 0 | 113.9 | 286.0 |
| WSLg | 1 MiB | 8,193 | 1.19 | 51.03 | 0.600 | 20.26 | 0 | 5.1 | 213.2 |
| WSLg | 10 MiB | 81,921 | 20.30 | 11.97 | 0.589 | 21.15 | 0 | 23.5 | 237.2 |
| WSLg | 50 MiB | 409,601 | 158.93 | 2.48 | 0.153 | 19.65 | 0 | 114.3 | 338.4 |

Build includes generating the input and constructing the document. First draw starts when
attaching the built document. Draw measures from dispatch until the active editor finishes
CPU Render, not GPU presentation or a physical display frame. Sizes are tested in sequence,
so cache warm-up and frame timing differ. The views retained at most 57 row layouts combined.
All three hosts released each tested document after both views were detached.

Heap delta uses `HeapSizeBytes - FragmentedBytes` from the last full blocking collection,
relative to the baseline immediately before generating each sample in the same process.
Only the probes force collections. RSS is absolute, not incremental or peak. On all three hosts
the delta before attaching either view was 113.5 MiB for 50 MiB of input. Do not extrapolate
to wrapped text, large schemas or external language services.

In a separate macOS console probe on .NET 10.0.16, eliminating the intermediate chunk strings
during the 50 MiB read reduced total managed allocations from 208.89 to 115.86 MiB. Occupied
heap after compaction was 113.58 MiB in both cases. In that process `GC.GetTotalMemory` gave
227.17 MiB after compaction. This discrepancy is why the desktop probes use collection stats
rather than the live estimate in the Playground status panel.
