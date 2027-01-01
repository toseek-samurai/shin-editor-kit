# Local file projects

This source-only .NET 10 lab adds a filesystem boundary to the in-memory
[Workspace](../EditorKit.Workspace). Core, virtual editors, LSP and server-side
consumers do not need to reference this assembly. A folder is explicitly chosen
by the host. Use trusted directories; path checks are not an OS sandbox.

```csharp
using EditorKit.Files;

using var project = new FileProject(absoluteFolder, (path, document) => languages.ForFile(path, document));
await project.RefreshAsync(token);
var current = await project.OpenAsync("src/main.ts", token);
var matches = await project.SearchAsync("invoice", wholeWord: true, token: token);
if (!matches.Items.IsEmpty)
{
    var match = matches.Items[0];
    var destination = await project.RevealAsync(match, token);
    // Bind destination.Editor and select match.Line, match.Column and match.Length.
}
await project.SaveAsync(current, token);
```

The optional language factory belongs to the host. Omit it for plain text. Keep
one owner context for operations, editor changes, tabs and view bindings. Dispose
host-owned analyzers at close. Resume watching on activation and refresh after
resuming; events may have been missed. `DiskChanged` can run on any thread.
Schedule `RefreshAsync` on the owner, coalescing while another operation or an
edit review is in progress. Stop with `Watch(false)`. Dispose at session end.

## Contracts

- Pass normalized relative names using forward slashes, not arbitrary OS paths.
  The catalog includes UTF-8 source candidates from the extension list in
  [ProjectDisk](ProjectDisk.cs), not hidden files, linked paths or build caches.
  Nested .gitignore rules are applied per directory using [Ignore](https://www.nuget.org/packages/Ignore/0.2.1).
  A parent exclusion is not reopened by a nested rule. Index bounds: 50,000 entries,
  64 directory levels and 2 MiB per source. Unsupported or binary files are
  never treated as empty. No build, plugin, language server or script is launched.
- File metadata is separate from loaded buffers. Search uses immutable open revisions
  before disk text. Results carry a short excerpt and a revision check, not a strong
  reference to the entire file. Respect the truncation flag and skipped-file count.
- Refresh accepts clean external changes into the same editor. Dirty files with
  divergent disk text, missing files and unavailable paths remain open. A regular
  save requires the expected disk fingerprint. Explicit reload discards changes;
  alternatively create a new file with the draft. The original encoding marker and
  existing line breaks survive ordinary saves. Close refuses a dirty file by default.
- Create requires an existing directory and a free path. A move has a distinct
  name and the same extension. Preview before applying; a plan is single-use and
  bound to one project. Finish saving the participating buffers first. The writer
  stages adjacent files, rechecks original bytes and avoids replacing a new target.
  Once committing, cancellation does not interrupt the batch. I/O failure triggers
  best-effort rollback. Retained .editorkit-*.tmp backups require manual inspection
  if rollback fails. This does not provide crash recovery, distributed locking,
  symlink-race isolation or a filesystem undo stack.

## Optional JS/TS import planning

```csharp
var imports = new EditorKit.TypeScriptProjects.TypeScriptImports();
var callers = await imports.LinkedFilesAsync(project, "src/main.ts", reverse: true, token);
if (callers.FirstOrDefault()?.Site is { } first)
{
    var caller = await project.RevealAsync(first, token);
    // Select first.Line / first.Column / first.Length in caller.Editor.
}
var plan = await project.PreviewRenameAsync("src/main.ts", "src/shop.ts", imports, token);
// Display plan.Source, plan.Target and the complete plan.Edits; recheck host approval.
if (approved) await project.ApplyRenameAsync(plan, token);
```

[TypeScriptImports](../EditorKit.TypeScriptProjects/TypeScriptImports.cs) uses the
verified runtime from the optional TypeScript lab. The worker receives only
indexed scripts, virtual names and local tsconfig inputs, not an OS root.
Forward links read the source and configs. Reverse links read all callers on
demand and keep only the first site per file, with a short preview and a
revision guard. Both use open working copies. Requery if a stale hit is refused.

Resolution checks the nearest supplied tsconfig.json, including local extends,
paths and legacy baseUrl. The script catalog, not include/exclude, limits
visibility. A rewrite must resolve against the new catalog and preserve the
alias family. Exact aliases needing config edits, invalid configs and stale
reviews block the move. The planner never edits configs. Computed paths and
framework markup are not inferred. Limit: 4,096 inputs, 32 MiB, 64 configs
(96,000 UTF-16 units), 4,096 results and 1 MiB per worker frame. Without a
matching provider a move only renames the file; surface this explicitly in review.

See [offline tests](../EditorKit.Workspace.Tests/FileProjectTests.cs).
