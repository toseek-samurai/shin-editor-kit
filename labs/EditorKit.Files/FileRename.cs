using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Files;

public sealed record ImportEdit(string Path, int Start, string Before, string After);

/// <summary>Only sees approved relative paths and source strings, never OS paths or file handles.</summary>
public interface IFileImports
{
    bool Supports(string path);
    bool IsConfiguration(string path) => false;
    bool Includes(string path) => Supports(path) || IsConfiguration(path);
    Task<ImmutableArray<ImportEdit>> PlanAsync(string source, string target,
        IReadOnlyDictionary<string, string> inputs, CancellationToken token);
}

public sealed class FileRename
{
    internal FileRename(FileProject owner, string from, string to, IFileImports? imports,
        Dictionary<string, string> stamps, ImmutableArray<ImportEdit> edits)
    {
        Owner = owner;
        Source = from;
        Target = to;
        Imports = imports;
        Stamps = stamps;
        Edits = edits;
    }

    internal FileProject Owner { get; }
    internal Dictionary<string, string> Stamps { get; }
    internal IFileImports? Imports { get; }
    internal bool Used { get; set; }
    public string Source { get; }
    public string Target { get; }
    public bool ChecksImports => Imports != null;
    public ImmutableArray<ImportEdit> Edits { get; }
}

public sealed partial class FileProject
{
    public Task<FileRename> PreviewRenameAsync(string source, string target, IFileImports? imports = null,
        CancellationToken token = default) => Run(async ct =>
    {
        ProjectDisk.Validate(source);
        ProjectDisk.Validate(target);
        if (StringComparer.OrdinalIgnoreCase.Equals(source, target) || Path.GetExtension(source) != Path.GetExtension(target))
            throw new IOException("Choose a distinct name with the same extension.");
        if (imports?.Supports(source) != true) imports = null;
        RequireClean(source, imports);
        var inputs = await Task.Run(() => ReadScope(source, target, imports, ct), ct);
        var edits = imports == null ? ImmutableArray<ImportEdit>.Empty :
            await imports.PlanAsync(source, target, inputs.ToDictionary(p => p.Key, p => p.Value.Text), ct);
        ct.ThrowIfCancellationRequested();
        RequireClean(source, imports);
        return new FileRename(this, source, target, imports, inputs.ToDictionary(p => p.Key, p => p.Value.Fingerprint), edits);
    }, token);

    private void RequireClean(string source, IFileImports? imports)
    {
        if (open.Values.Any(b => (b.Path == source || imports?.Includes(b.Path) == true) &&
                (b.Status != DiskStatus.Current || b.Editor.IsModified)))
            throw new IOException("Save or resolve affected buffers before renaming.");
    }

    private Dictionary<string, SourceFile> ReadScope(string source, string target, IFileImports? imports, CancellationToken ct)
    {
        var index = disk.Scan(ct, target);
        if (File.Exists(disk.Resolve(target))) throw new IOException("Target already exists.");
        if (imports != null && index.OversizedPaths.Any(imports.Includes))
            throw new IOException("Oversized script or configuration. Choose a smaller folder for import review.");
        var files = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in index.Files)
        {
            if (entry.Path != source && imports?.Includes(entry.Path) != true) continue;
            ct.ThrowIfCancellationRequested();
            if ((total += entry.Bytes) > MaxImportBytes || files.Count >= MaxImportFiles)
                throw new IOException("Choose a smaller folder for import review.");
            files.Add(entry.Path, disk.Read(entry.Path));
        }
        if (!files.ContainsKey(source)) throw new IOException("Source is not indexed.");
        return files;
    }

    public Task ApplyRenameAsync(FileRename plan, CancellationToken token = default) => Run(async ct =>
    {
        if (plan.Owner != this || plan.Used) throw new InvalidOperationException("Review this rename again.");
        plan.Used = true;
        RequireClean(plan.Source, plan.Imports);
        var buffers = open.Values.ToDictionary(b => b, b => b.Editor.Snapshot);
        var writes = await Task.Run(() =>
        {
            var inputs = ReadScope(plan.Source, plan.Target, plan.Imports, ct);
            if (inputs.Count != plan.Stamps.Count || inputs.Any(p => plan.Stamps.GetValueOrDefault(p.Key) != p.Value.Fingerprint))
                throw new IOException("Project changed since review. Preview again.");
            var edits = plan.Edits.ToLookup(e => e.Path);
            var result = new List<DiskWrite>();
            foreach (string path in edits.Select(g => g.Key).Append(plan.Source).Distinct())
            {
                if (!inputs.TryGetValue(path, out var source) || plan.Imports?.IsConfiguration(path) == true)
                    throw new IOException("Unknown import source.");
                int bound = source.Text.Length;
                var changed = new System.Text.StringBuilder(source.Text);
                foreach (var e in edits[path].OrderByDescending(e => e.Start))
                {
                    if (e.Start < 0 || string.IsNullOrEmpty(e.Before) || e.Before.Length > bound - e.Start ||
                        !source.Text.AsSpan(e.Start, e.Before.Length).SequenceEqual(e.Before))
                        throw new IOException("Invalid import range.");
                    changed.Remove(e.Start, e.Before.Length).Insert(e.Start, e.After);
                    bound = e.Start;
                }
                result.Add(new(path, path == plan.Source ? plan.Target : path, source.Fingerprint, changed.ToString(), source.Bom));
            }
            return result;
        }, ct);
        RequireClean(plan.Source, plan.Imports);
        if (buffers.Any(pair => pair.Key.Editor.Snapshot != pair.Value))
            throw new IOException("Buffers changed during review.");
        var committed = await Task.Run(() => new DiskBatch(disk).Commit(writes, ct), ct);
        if (disposed) return true;
        foreach (var write in writes)
        {
            if (!open.TryGetValue(write.Source!, out var file)) continue;
            if (write.Target != file.Path)
            {
                var editor = file.Editor;
                workspace.Close(file.Document.Uri);
                open.Remove(file.Path);
                file.Path = write.Target;
                file.Document = Bind(file.Path, editor);
                open.Add(file.Path, file);
            }
            if (file.Editor.Snapshot == buffers[file]) Install(file, new(write.Text, write.Bom, committed[write.Target]));
            else file.Status = DiskStatus.Changed;
        }
        Index = await Task.Run(() => disk.Scan(CancellationToken.None));
        return true;
    }, token);
}
