using EditorKit.Core;
using EditorKit.Workspace;

namespace EditorKit.Files;

public enum DiskStatus { Current, Changed, Missing, Unavailable }

public sealed class FileBuffer
{
    internal FileBuffer(string path, WorkspaceDocument document, SourceFile source)
    {
        Path = path;
        Document = document;
        Accept(source.Fingerprint, source.Bom);
    }

    public WorkspaceDocument Document { get; internal set; }
    public EditorDocument Editor => Document.Buffer;
    public string Path { get; internal set; }
    public DiskStatus Status { get; internal set; }
    public bool HasBom { get; private set; }
    internal string Stamp { get; private set; } = "";
    internal void Accept(string stamp, bool bom)
    {
        Stamp = stamp;
        HasBom = bom;
        Status = DiskStatus.Current;
    }
}

/// <summary>One owner context for buffers and commands. Disk work runs on workers. The host owns language lifetimes.</summary>
public sealed partial class FileProject : IDisposable
{
    private readonly ProjectDisk disk;
    private readonly EditorWorkspace workspace = new();
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, FileBuffer> open = new(StringComparer.Ordinal);
    private readonly Func<string, EditorDocument, EditorLanguage>? language;
    private readonly CancellationTokenSource lifetime = new();
    private ProjectMonitor? monitor;
    private volatile bool disposed;

    public FileProject(string root, Func<string, EditorDocument, EditorLanguage>? language = null)
    {
        disk = new(root);
        this.language = language;
    }

    public string Root => disk.Root;
    public FileIndex Index { get; private set; } = FileIndex.Empty;
    public IReadOnlyCollection<FileBuffer> Buffers => open.Values;
    public FileBuffer? Find(string path) => open.GetValueOrDefault(path);
    public bool HasChanges => open.Values.Any(d => d.Editor.IsModified);
    public bool IsWatching => monitor != null;
    /// <summary>Raised off the UI thread. Post RefreshAsync to the owner context.</summary>
    public event Action? DiskChanged;

    public void Watch(bool enabled)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (enabled) monitor ??= new(Root, () => { if (!disposed) DiskChanged?.Invoke(); });
        else { monitor?.Dispose(); monitor = null; }
    }

    public Task RefreshAsync(CancellationToken token = default) => Run(async ct =>
    {
        var paths = open.ToDictionary(pair => pair.Key, pair => pair.Value.Stamp);
        var (index, revisions) = await Task.Run(() =>
        {
            var catalog = disk.Scan(ct);
            var visible = catalog.Files.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
            var result = new List<(string Path, DiskStatus Status, SourceFile? Source)>();
            foreach (var (path, stamp) in paths)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!visible.Contains(path))
                        result.Add((path, File.Exists(disk.Resolve(path)) ? DiskStatus.Unavailable : DiskStatus.Missing, null));
                    else
                    {
                        var fresh = disk.Read(path);
                        result.Add((path, DiskStatus.Current, fresh.Fingerprint == stamp ? null : fresh));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                { result.Add((path, DiskStatus.Unavailable, null)); }
            }
            return (catalog, result);
        }, ct);
        ct.ThrowIfCancellationRequested();
        Index = index;
        foreach (var (path, status, source) in revisions)
        {
            if (!open.TryGetValue(path, out var buffer)) continue;
            if (source == null) buffer.Status = status;
            else if (buffer.Editor.IsModified) buffer.Status = DiskStatus.Changed;
            else Install(buffer, source);
        }
        return true;
    }, token);

    public Task<FileBuffer> OpenAsync(string path, CancellationToken token = default) => OpenCore(path, null, token);

    /// <summary>Adopt an untouched catalog document only if disk still agrees with the analyzed text.</summary>
    internal Task<FileBuffer> OpenPreparedAsync(string path, EditorDocument prepared, CancellationToken token = default) =>
        OpenCore(path, prepared, token);

    private Task<FileBuffer> OpenCore(string path, EditorDocument? prepared, CancellationToken token) => Run(async ct =>
    {
        if (Find(path) is { } found)
        {
            if (prepared != null && found.Editor != prepared) throw new IOException("Document has changed. Retry navigation.");
            return found;
        }
        if (!Index.Files.Any(f => f.Path == path)) throw new IOException("Select a file from the current index.");
        var source = await Task.Run(() => disk.Read(path), ct);
        ct.ThrowIfCancellationRequested();
        if (prepared != null && (prepared.Version != 0 || prepared.IsReadOnly || prepared.GetText() != source.Text))
            throw new IOException("Source has changed. Refresh the project before navigating.");
        return Attach(path, source, prepared);
    }, token);

    public Task<FileBuffer> CreateAsync(string path, string text = "", CancellationToken token = default) => Run(async ct =>
    {
        if (Find(path) != null) throw new IOException("This path already has a buffer.");
        var (index, source) = await Task.Run(() =>
        {
            disk.Scan(ct, path);
            new DiskBatch(disk).Commit([new(null, path, null, text, false)], ct);
            return (disk.Scan(CancellationToken.None), disk.Read(path));
        }, ct);
        ObjectDisposedException.ThrowIf(disposed, this);
        Index = index;
        return Attach(path, source);
    }, token);

    public Task SaveAsync(FileBuffer file, CancellationToken token = default) => Run(async ct =>
    {
        Ensure(file);
        if (file.Status != DiskStatus.Current) throw new IOException("Resolve the external change first.");
        var text = file.Editor.Snapshot;
        string path = file.Path;
        var stamp = await Task.Run(() =>
        {
            var entries = disk.Scan(ct);
            if (!entries.Files.Any(e => e.Path == path)) throw new IOException("File is no longer indexed.");
            return new DiskBatch(disk).Commit([new(path, path, file.Stamp, text.GetText(), file.HasBom)], ct)[path];
        }, ct);
        if (!disposed)
        {
            file.Accept(stamp, file.HasBom);
            file.Editor.MarkSaved(text);
        }
        return true;
    }, token);

    public Task ReloadAsync(FileBuffer file, CancellationToken token = default) => Run(async ct =>
    {
        Ensure(file);
        if (!Index.Files.Any(f => f.Path == file.Path)) throw new IOException("File no longer indexed.");
        var before = file.Editor.Snapshot;
        var source = await Task.Run(() => disk.Read(file.Path), ct);
        ct.ThrowIfCancellationRequested();
        if (file.Editor.Snapshot != before) throw new IOException("Buffer changed during reload.");
        Install(file, source);
        return true;
    }, token);

    public bool Close(FileBuffer file, bool discard = false)
    {
        Ensure(file);
        if (gate.CurrentCount == 0 || !discard && file.Editor.IsModified) return false;
        workspace.Close(file.Document.Uri);
        return open.Remove(file.Path);
    }

    private void Ensure(FileBuffer file)
    {
        if (Find(file.Path) != file) throw new InvalidOperationException("Buffer does not belong to this project.");
    }

    private FileBuffer Attach(string path, SourceFile source, EditorDocument? prepared = null)
    {
        var file = new FileBuffer(path, Bind(path, prepared ?? new(source.Text)), source);
        open.Add(path, file);
        return file;
    }

    private WorkspaceDocument Bind(string path, EditorDocument editor) =>
        workspace.Open(new Uri(disk.Resolve(path)), editor, _ => language?.Invoke(path, editor) ?? new());

    private static void Install(FileBuffer buffer, SourceFile source)
    {
        var editor = buffer.Editor;
        if (editor.GetText() != source.Text) editor.Replace(default, editor.End, source.Text);
        editor.MarkSaved(editor.Snapshot);
        buffer.Accept(source.Fingerprint, source.Bom);
    }

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        await gate.WaitAsync(linked.Token);
        try { return await action(linked.Token); }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        monitor?.Dispose();
        monitor = null;
        DiskChanged = null;
        workspace.Dispose();
        open.Clear();
        lifetime.Dispose();
    }
}
