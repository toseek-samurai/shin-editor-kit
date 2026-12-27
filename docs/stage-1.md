# Stage 1: snapshots and transactions

## One writer, many readers

[EditorDocument](../src/EditorKit.Core/EditorDocument.cs) is single-writer. Capture its `Snapshot` once before handing work to another thread. A [TextSnapshot](../src/EditorKit.Core/TextSnapshot.cs) is immutable and does not keep the writer, UI views or history alive. It can be read by line, by range or via `WriteTo(TextWriter)`. It is not a serialized backup.

```csharp
var document = new EditorDocument("red\r\nblue");
var basis = document.Snapshot;
var comparison = EditorDocument.ReadOnly(basis);
var change = document.ApplyEdits(basis,
    new TextEdit(new(0, 0), new(0, 3), "green"),
    new TextEdit(new(1, 0), new(1, 4), "orange"));

// The current text is green/orange. The other view still shows red/blue.
document.Undo(); // one history step, new revision, original clean state
```

- An edit's half-open range belongs to the **original snapshot**. Positions use zero-based lines and UTF-16 columns. Replacements may be supplied in any order. The editor rejects stale or foreign snapshots, overlapping ranges and ambiguous edits with the same start. Empty and unchanged batches publish nothing.
- A successful batch produces one revision and one [TextChange](../src/EditorKit.Core/TextChange.cs). Its deltas use absolute UTF-16 offsets before and after the edit. For an insertion at a tracked position, `Translate(point, AnchorAffinity.Before)` stays to its left; `After` moves to its right. For a point inside a replacement the choice is between its two edges. Sessions clamp the result to a grapheme boundary. A position between CR and LF resolves to one side of the break, never a phantom line.
- The change event is synchronous. Finish delivering the event before making any other edit. Background providers must return to the writer to apply changes, and must discard stale results rather than applying them to a newer snapshot.
- A save belongs to the host. Write the captured snapshot, then on success call `document.MarkSaved(snapshot)` on the writer. Later typing stays dirty. A completion older than the last acknowledged save returns false. The host still has to serialize writes to persistent storage; marking a revision cannot order disk operations.
- Undo/redo produce monotonically increasing revision numbers. Dirty state compares history states, not a string hash. Undo back to the saved state is clean; manually retyping identical text is still a different state. History is bounded by 512 transactions, 2,097,152 removed plus inserted UTF-16 units and 262,144 stored selection ranges (before + after). This is not a hard byte limit on nodes or snapshots held by consumers.
- Local changes retain persistent roots. Multi-selection transactions with 16 or more changed spans store the removed and inserted strings plus offsets instead. Undo/redo replays those payloads against the current tree. This avoids retaining most of a large document for each scattered keystroke. A view identity token, never a session reference, associates a multi-edit with its author. See [measurements](performance.md#multiple-carets).

## Storage and trade-offs

[TextTree](../src/EditorKit.Core/TextTree.cs) is a persistent AVL rope. Branch summaries index length, breaks, leading/trailing fragments and maximum line length. A CR at the end of one subtree and LF at the beginning of the other are counted as one break. Inserts copy bounded leaves and the affected paths. A batch partitions replacements by subtree and writes a touched leaf once when possible. Ranges crossing a split are applied after the edits on either side.

A snapshot capture is a reference read. The costs move to edits: a small string or a series of single-character edits can allocate more than the [stage 0](stage-0.md) mutable model. The grapheme check uses a local window when a safe boundary is available and falls back to full-line segmentation for long clusters or runs without a nearby restart. Large non-ASCII lines and long-lived snapshots remain profiling targets.

## Local measurements

One macOS arm64 Release comparison, same fixtures before and after. The table shows **median microseconds per insert/remove pair**, ten warm-ups and 100 measured pairs. It excludes UI and does not estimate end-to-end typing latency. Ordinary cases use document APIs; the combining-mark case additionally moves a session caret.

| Fixture | Mutable prototype | Stage 1 | Stage 1 allocated per pair |
| --- | ---: | ---: | ---: |
| 32 short lines | 0.5 | 1.0 | 3,056 B |
| 100k lines, fixed midpoint | 0.5 | 2.1 | 4,480 B |
| 100k lines, newline at start | 52.6 | 2.5 | 4,488 B |
| 100k lines, distributed positions | 1.0 | 5.2 | 4,481 B |
| 1 MiB ASCII line | 34.2 | 1.7 | 4,384 B |
| 131,072 units, combining accents and cursor movement | 2,277.2 | 8.3 | 3,904 B |

Indenting 100k rows initially allocated 204.99 MiB. Partitioning the batch and avoiding redundant sorting reduced that to 22.75 MiB. The first operation took 91.75 ms, then 45.58 ms median over seven repeats, excluding undo. This is still long enough to miss frames. Reproduce using [the comparison project](../benchmarks/EditorKit.Comparison/Program.cs). Allocation is per thread, not retained memory. Do not turn these timings into CI thresholds.

## Verification and remaining work

- 30 Release tests on macOS: line-index and randomized string oracles, crossed chunk boundaries, CRLF, Unicode, snapshots, delayed saves, rejected edits, undo/redo, read-only views and multiline indentation.
- Avalonia native synthetic smoke on macOS arm64, Windows 11 x64 and Ubuntu 24.04 x64 via WSLg. The separate WPF probe ran on Windows and checked shared edits, indentation, undo and painting. Binaries for the latter two OS targets were built on macOS. These are not independent source builds on those operating systems.
- In the Playground, pin B, type in A, then unpin B. Changes to B while pinned are blocked in the model, not just by the toolbar. Block indent uses one transaction, preserves reversed selections and excludes a trailing unselected line when the selection ends at column zero.
- Still to verify: native keyboard and IME behavior with real input, screen readers, high DPI, sustained memory under retained snapshots and worst-case latency. No persistent file save, language service or network integration is implied.
