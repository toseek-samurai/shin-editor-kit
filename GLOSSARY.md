# EditorKit

A host application owns workspaces and persistence. EditorKit provides editable documents, views and language assistance.

## Documents and views

**Document**: A shared, editable text and its undo and save history. Closing a view need not close the document.

**Snapshot**: The exact, immutable text of a document at a particular revision. Matching version numbers alone do not make two snapshots interchangeable.

**View**: A presentation of a document with its own selection set, scroll position and folds. A pinned view displays a fixed snapshot.

**Selection**: A directional range from a fixed anchor to a moving caret. Equal endpoints mean an insertion point. A selection set is ordered by position, with one primary range for focus, scrolling and text composition.

**Logical line**: Text between line endings. A long logical line may occupy multiple visual rows or be hidden by a fold.

**Transaction**: A group of replacements applied together or not at all. A retained transaction is undone in one step.

## Language assistance

**Language context**: The vocabulary and rules available to one view, such as its permitted station names.

**Diagnostic**: A problem or advisory tied to a span of a specific revision.

**Estimated plan**: A planner's proposed operations for a particular query and context. An estimate is neither a measured execution nor an index recommendation.

**Language server session**: An explicitly shared set of buffers and a connection to a trusted server. Protocol versions belong to that session only.

**Rename preview**: Unapplied changes grouped by known document URI and original snapshot. The host owns confirmation and any subsequent writes.

**Completion**: A proposed replacement at the current insertion point. It can include additional changes to the same revision and a sequence of editable fields.

**Snippet field**: An editable span relative to the inserted text, visited with Tab or Shift+Tab. It does not execute code.

**Keymap**: The per-view mapping from native gestures to editor commands and optional host callbacks.

**Quick fix**: An explicit, named correction for a diagnostic. It may cover several parts of the document and must leave the document unchanged if it cannot be applied in full.
_Avoid_: Automatic repair, silent correction

## Embedded languages

**Host language**: The language that defines the delimiters of an embedded region. A host application and a host language are different things.

**Projection**: A virtual view of part of a snapshot, with a correspondence between positions in the outer and inner text.

**Hole**: An interruption of the embedded text owned by the host language. A placeholder can stand in for a hole during analysis but cannot be edited by the embedded language.
