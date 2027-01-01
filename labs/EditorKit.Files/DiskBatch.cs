namespace EditorKit.Files;

internal sealed record DiskWrite(string? Source, string Target, string? Expected, string Text, bool Bom);

// Stage in each destination directory. Commit is deliberately non-cancellable once the first file moves.
// Backups are retained if rolling back would overwrite a concurrent edit.
internal sealed class DiskBatch(ProjectDisk disk)
{
    private sealed class Prepared(DiskWrite write, string destination, string stage, string? source)
    {
        public DiskWrite Write => write;
        public string Target => destination;
        public string Stage => stage;
        public string? Source => source;
        public string? Backup;
        public bool Installed;
        public string Fingerprint = "";
    }

    private static string Temporary(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, $".editorkit-{Guid.NewGuid():N}.tmp");

    internal Dictionary<string, string> Commit(IEnumerable<DiskWrite> writes, CancellationToken token)
    {
        var prepared = new List<Prepared>();
        var stamps = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var write in writes)
            {
                token.ThrowIfCancellationRequested();
                var target = disk.Resolve(write.Target);
                var source = write.Source == null ? null : disk.Resolve(write.Source);
                if (source != null && (File.GetAttributes(source) & FileAttributes.ReadOnly) != 0)
                    throw new IOException("A source file is read-only.");
                var item = new Prepared(write, target, Temporary(target), source);
                byte[] bytes = SourceFile.Encode(write.Text, write.Bom);
                using (var output = new FileStream(item.Stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    prepared.Add(item);
                    output.Write(bytes);
                    output.Flush(true);
                }
                if (!OperatingSystem.IsWindows() && source != null)
                    File.SetUnixFileMode(item.Stage, File.GetUnixFileMode(source));
                item.Fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                stamps.Add(write.Target, item.Fingerprint);
            }

            token.ThrowIfCancellationRequested();
            foreach (var item in prepared)
            {
                _ = disk.Resolve(item.Write.Target);
                if (item.Source != null)
                {
                    if (disk.Read(item.Write.Source!).Fingerprint != item.Write.Expected)
                        throw new IOException("File changed on disk. Refresh and review again.");
                    string backup = Temporary(item.Source);
                    if (item.Source == item.Target)
                    {
                        File.Replace(item.Stage, item.Target, backup);
                        item.Installed = true;
                    }
                    else File.Move(item.Source, backup);
                    item.Backup = backup;
                    if (SourceFile.Read(backup).Fingerprint != item.Write.Expected)
                        throw new IOException("Concurrent edit detected.");
                }
                if (!item.Installed)
                {
                    File.Move(item.Stage, item.Target);
                    item.Installed = true;
                }
            }
        }
        catch
        {
            bool restored = true;
            foreach (var item in prepared.AsEnumerable().Reverse())
            {
                try
                {
                    if (item.Installed)
                    {
                        if (disk.Read(item.Write.Target).Fingerprint != item.Fingerprint)
                            throw new IOException("Concurrent edit during rollback.");
                        File.Move(item.Target, item.Stage);
                    }
                    if (item.Backup != null)
                    {
                        _ = disk.Resolve(item.Write.Source!);
                        File.Move(item.Backup, item.Source!);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    restored = false;
                }
            }
            if (!restored) throw new IOException("Incomplete rollback. Review the files and retained .editorkit-*.tmp backups.");
            throw;
        }
        finally
        {
            foreach (var item in prepared) Cleanup(item.Stage);
        }
        foreach (var item in prepared)
            if (item.Backup != null) Cleanup(item.Backup);
        return stamps;
    }

    private static void Cleanup(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
