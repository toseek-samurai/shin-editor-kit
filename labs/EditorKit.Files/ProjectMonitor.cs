namespace EditorKit.Files;

// Native notifications are hints, not a change log. Reconcile from disk after a burst or overflow.
internal sealed class ProjectMonitor : IDisposable
{
    private readonly FileSystemWatcher watcher;
    private readonly Timer timer;
    private readonly Lock lifetime = new();
    private bool disposed;

    internal ProjectMonitor(string root, Action notify)
    {
        watcher = new(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        timer = new(_ => notify());
        watcher.Changed += OnChange;
        watcher.Created += OnChange;
        watcher.Deleted += OnChange;
        watcher.Renamed += (_, e) => { Signal(e.Name); Signal(e.OldName); };
        watcher.Error += (_, _) => Signal(null);
        try { watcher.EnableRaisingEvents = true; }
        catch { Dispose(); throw; }
    }

    private void OnChange(object sender, FileSystemEventArgs args) => Signal(args.Name);

    private void Signal(string? name)
    {
        if (name != null && name.Split(Path.DirectorySeparatorChar).Any(part => part != ".gitignore" && ProjectDisk.Skip(part))) return;
        lock (lifetime)
            if (!disposed) timer.Change(180, Timeout.Infinite);
    }

    public void Dispose()
    {
        lock (lifetime) disposed = true;
        watcher.Dispose();
        timer.Dispose();
    }
}
