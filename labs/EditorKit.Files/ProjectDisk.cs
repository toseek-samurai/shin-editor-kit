using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace EditorKit.Files;

public sealed record FileEntry(string Path, long Bytes, DateTime ModifiedUtc);
public sealed record FileIndex(ImmutableArray<FileEntry> Files, ImmutableArray<string> Folders, int Oversized)
{
    public ImmutableArray<string> OversizedPaths { get; internal init; } = [];
    internal static readonly FileIndex Empty = new([], [], 0);
}

internal sealed record SourceFile(string Text, bool Bom, string Fingerprint)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static SourceFile Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > ProjectDisk.MaxBytes) throw new InvalidDataException("File exceeds 2 MiB.");
        var data = new byte[checked((int)stream.Length)];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new IOException("File changed during read.");
        var bytes = data.AsSpan();
        if (bytes.Contains((byte)0)) throw new InvalidDataException("Binary or unsupported text encoding.");
        bool bom = bytes.StartsWith(Encoding.UTF8.Preamble);
        try { return new(Utf8.GetString(bytes[(bom ? 3 : 0)..]), bom, Convert.ToHexString(SHA256.HashData(bytes))); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("Expected UTF-8 text.", e); }
    }

    public static byte[] Encode(string text, bool bom)
    {
        if (text.Contains('\0') || text.Length > ProjectDisk.MaxBytes || Utf8.GetByteCount(text) + (bom ? 3 : 0) > ProjectDisk.MaxBytes)
            throw new InvalidDataException("Expected a UTF-8 source file no larger than 2 MiB.");
        var data = Utf8.GetBytes(text);
        return bom ? [.. Encoding.UTF8.Preamble, .. data] : data;
    }
}

internal sealed class ProjectDisk
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "target", "artifacts", "dist", "coverage", "out", "build", "vendor",
        "__pycache__", "TestResults", "venv", "Pods", "secrets", "credentials"
    };
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".sln", ".slnx", ".props", ".targets", ".fs", ".fsx", ".axaml", ".xaml", ".xml",
        ".html", ".htm", ".css", ".scss", ".vue", ".svelte", ".js", ".ts", ".jsx", ".tsx", ".mts", ".cts",
        ".mjs", ".cjs", ".json", ".jsonc", ".sql", ".md", ".txt", ".yaml", ".yml", ".toml", ".sh",
        ".java", ".kt", ".py", ".pyi", ".go", ".rs", ".rb", ".cpp", ".hpp", ".c", ".h", ".lua", ".swift"
    };

    internal ProjectDisk(string root)
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Choose an absolute project directory.", nameof(root));
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        CheckDirectory(Root);
    }

    public string Root { get; }

    private static void CheckDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Project folder unavailable or linked.");
    }

    internal static bool Skip(string name) => name.StartsWith('.') || Excluded.Contains(name) ||
        name.TrimEnd(' ', '.') != name || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
        name.Any(char.IsControl);

    private static bool Source(string name) => Extensions.Contains(Path.GetExtension(name)) &&
        !name.Contains("service-account", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("credentials", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("secrets.", StringComparison.OrdinalIgnoreCase);

    internal static void Validate(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 1024 || Path.IsPathRooted(relative) ||
            relative.Split('/').Any(s => string.IsNullOrWhiteSpace(s) || Skip(s)) || !Source(Path.GetFileName(relative)))
            throw new ArgumentException("Use a project-relative source path with '/' separators.", nameof(relative));
    }

    // Recheck the components at the point of use. An earlier catalog is not permission to follow a new link.
    public string Resolve(string relative)
    {
        Validate(relative);
        var path = Root;
        CheckDirectory(path);
        var segments = relative.Split('/');
        foreach (var folder in segments[..^1])
        {
            path = Path.Combine(path, folder);
            CheckDirectory(path);
        }
        path = Path.Combine(path, segments[^1]);
        var file = new FileInfo(path);
        if (file.LinkTarget != null || Directory.Exists(path) || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Links and directories cannot be opened as source files.");
        return path;
    }

    public SourceFile Read(string relative) => SourceFile.Read(Resolve(relative));

    public FileIndex Scan(CancellationToken token, string? destination = null)
    {
        if (destination != null) _ = Resolve(destination);
        var files = new List<FileEntry>();
        var folders = new List<string>();
        var rules = new List<(int Offset, Ignore.Ignore Rule)>();
        var oversized = ImmutableArray.CreateBuilder<string>();
        bool allowed = destination == null;
        Visit(Root, "", 0);
        if (!allowed) throw new IOException("The destination is excluded or its folder is unavailable.");
        files.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        folders.Sort(StringComparer.Ordinal);
        return new([.. files], [.. folders], oversized.Count) { OversizedPaths = oversized.ToImmutable() };

        bool Ignored(string path) => rules.Any(r => r.Rule.IsIgnored(path[r.Offset..]));

        void Visit(string directory, string prefix, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 64) throw new IOException("Project exceeds the folder depth limit.");
            CheckDirectory(directory);
            var ignore = new FileInfo(Path.Combine(directory, ".gitignore"));
            bool added = ignore.Exists && !ignore.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (added)
            {
                if (ignore.Length > 128 * 1024) throw new InvalidDataException("Ignore rules exceed 128 KiB.");
                var rule = new Ignore.Ignore();
                rule.Add(File.ReadAllLines(ignore.FullName));
                rules.Add((prefix.Length, rule));
            }
            if (destination != null && destination.StartsWith(prefix, StringComparison.Ordinal) &&
                !destination.AsSpan(prefix.Length).Contains('/') && !Ignored(destination)) allowed = true;

            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (Skip(item.Name) || (item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden)) != 0) continue;
                string path = prefix + item.Name;
                if (Ignored(path)) continue;
                if (item is DirectoryInfo folder)
                {
                    if (Ignored(path + "/")) continue;
                    folders.Add(path);
                    Visit(folder.FullName, path + "/", depth + 1);
                }
                else if (item is FileInfo file && Source(file.Name))
                {
                    if (file.Length > MaxBytes) oversized.Add(path);
                    else files.Add(new(path, file.Length, file.LastWriteTimeUtc));
                }
                if (files.Count + folders.Count + oversized.Count > 50_000)
                    throw new IOException("Choose a smaller project (50,000 entries maximum).");
            }
            if (added) rules.RemoveAt(rules.Count - 1);
        }
    }
}
