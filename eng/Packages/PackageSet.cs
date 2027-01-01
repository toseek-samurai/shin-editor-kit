using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace EditorKit.Packaging;

internal sealed class PackageSet(string directory, string version, string revision, bool includeRuntime)
{
    private readonly string releaseNotes = ReadReleaseNotes(version);

    // Independently check what NuGet actually serialized, not just the MSBuild property.
    private static string ReadReleaseNotes(string version)
    {
        var lines = File.ReadAllLines("CHANGELOG.md");
        var heading = $"## {version}";
        int start = Array.IndexOf(lines, heading);
        if (start < 0 || start != Array.LastIndexOf(lines, heading))
            throw new InvalidDataException($"Expected exactly one '{heading}' section in CHANGELOG.md.");

        var body = lines.Skip(start + 1).TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal)).ToArray();
        if (!body.Any(line => line.StartsWith("- ", StringComparison.Ordinal) &&
                              line.Length > 2 && !char.IsWhiteSpace(line[2])))
            throw new InvalidDataException($"Missing release notes for {version} in CHANGELOG.md.");
        return string.Join('\n', body).Trim();
    }

    // Portable PDB Embedded Source record, ECMA-335 extension used by Roslyn.
    private static readonly Guid EmbeddedSource = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");

    // Public distribution boundary. New dependencies and new packages need an explicit review.
    private static readonly Dictionary<string, string[]> Dependencies = new()
    {
        ["EditorKit.Core"] = [],
        ["EditorKit.Json"] = ["EditorKit.Core"],
        ["EditorKit.Avalonia"] = ["EditorKit.Core", "Avalonia"],
        ["EditorKit.Wpf"] = ["EditorKit.Core"],
        ["EditorKit.CSharp"] = ["EditorKit.Core", "Microsoft.CodeAnalysis.CSharp"],
        ["EditorKit.JavaScript"] = ["EditorKit.Core", "Acornima"],
        ["EditorKit.Markdown"] = ["EditorKit.Core", "Markdig"],
        ["EditorKit.Lsp"] = ["EditorKit.Core", "StreamJsonRpc"],
        ["EditorKit.Sql"] = ["EditorKit.Core", "SqlParserCS"]
    };

    public string Feed => directory;
    public string Version => version;
    public bool IncludesRuntime => includeRuntime;
    public IEnumerable<string> Ids => includeRuntime ? Libraries.Append(TypeScriptAssets.Id) : Libraries;
    internal static IEnumerable<string> Libraries => Dependencies.Keys.Select(PackageId);
    private static string PackageId(string assembly) => "Shin." + assembly;
    public string Archive(string id) => Path.Combine(directory, $"{id}.{version}.nupkg");

    public void Inspect(bool writeChecksums)
    {
        var files = Libraries.SelectMany(id => new[] { Archive(id), Path.ChangeExtension(Archive(id), ".snupkg") })
            .Concat(includeRuntime ? [Archive(TypeScriptAssets.Id)] : Array.Empty<string>())
            .Order(StringComparer.Ordinal).ToArray();
        var manifest = Path.Combine(directory, "SHA256SUMS");
        string[] expected = writeChecksums ? files : [.. files, manifest];
        var actual = Directory.EnumerateFileSystemEntries(directory).ToHashSet(StringComparer.Ordinal);
        actual.SymmetricExceptWith(expected);
        if (actual.Count != 0)
            throw new InvalidDataException($"Missing or unexpected candidate files: {string.Join(", ", actual)}");

        foreach (var (assembly, dependencies) in Dependencies) InspectPair(assembly, dependencies);
        if (includeRuntime)
            CheckRelease(TypeScriptAssets.Inspect(Archive(TypeScriptAssets.Id), version), TypeScriptAssets.Id);
        var hashes = files.Select(path =>
        {
            using var file = File.OpenRead(path);
            return $"{Convert.ToHexStringLower(SHA256.HashData(file))}  {Path.GetFileName(path)}";
        });
        if (writeChecksums) File.WriteAllText(manifest, string.Join('\n', hashes) + "\n");
        else if (!File.ReadLines(manifest).SequenceEqual(hashes))
            throw new InvalidDataException("Candidate bytes do not match SHA256SUMS.");
        string runtime = includeRuntime ? " and TypeScript runtime" : "";
        Console.WriteLine($"Verified {Dependencies.Count} package/symbol pairs{runtime}, version {version} in {directory}");
    }

    private void CheckRelease(XElement metadata, string id)
    {
        const string repository = "https://github.com/toseek-samurai/shin-editor-kit";
        var ns = metadata.Name.Namespace;
        var source = metadata.Element(ns + "repository");
        if (metadata.Element(ns + "projectUrl")?.Value != repository ||
            (string?)source?.Attribute("type") != "git" ||
            (string?)source.Attribute("url") != repository ||
            (string?)source.Attribute("commit") != revision)
            throw new InvalidDataException($"{id}: expected repository revision {revision}.");
        if (metadata.Elements(ns + "releaseNotes").SingleOrDefault()?.Value.ReplaceLineEndings("\n") != releaseNotes)
            throw new InvalidDataException($"{id}: release notes must match CHANGELOG.md for {version}.");
    }

    private void InspectPair(string assembly, string[] dependencies)
    {
        var id = PackageId(assembly);
        var tfm = assembly == "EditorKit.Wpf" ? "net10.0-windows7.0" : "net10.0";
        var stem = $"lib/{tfm}/{assembly}";
        using var package = ZipFile.OpenRead(Archive(id));
        using var symbols = ZipFile.OpenRead(Path.ChangeExtension(Archive(id), ".snupkg"));
        var metadata = CheckFiles(package, id, version, ["README.md", "shin-editorkit.png", stem + ".dll", stem + ".xml"]);
        CheckRelease(metadata, id);
        CheckGallery(package, metadata, id, $"src/{assembly}");
        CheckRelease(CheckFiles(symbols, id, version, [stem + ".pdb"]), id + ".snupkg");
        var ns = metadata.Name.Namespace;
        if (metadata.Element(ns + "license")?.Value != "Apache-2.0" ||
            string.IsNullOrWhiteSpace(metadata.Element(ns + "description")?.Value) ||
            string.IsNullOrWhiteSpace(metadata.Element(ns + "tags")?.Value) ||
            metadata.Element(ns + "readme")?.Value != "README.md")
            throw new InvalidDataException($"{id}: incorrect package metadata.");

        var group = metadata.Element(ns + "dependencies")!.Elements(ns + "group").Single();
        var declared = group.Elements(ns + "dependency").ToArray();
        var expected = dependencies.Select(d => Dependencies.ContainsKey(d) ? PackageId(d) : d);
        if ((string?)group.Attribute("targetFramework") != tfm ||
            !declared.Select(d => (string?)d.Attribute("id")).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Order(StringComparer.Ordinal)) ||
            declared.Any(d => (string?)d.Attribute("id") == PackageId("EditorKit.Core") && (string?)d.Attribute("version") != version))
            throw new InvalidDataException($"{id}: unexpected framework or dependency graph.");

        CheckSymbols(package, symbols, stem, revision.Length == 64);
    }

    internal static void CheckGallery(ZipArchive archive, XElement metadata, string id, string project)
    {
        var ns = metadata.Name.Namespace;
        if (metadata.Element(ns + "title")?.Value.StartsWith("Shin EditorKit: ", StringComparison.Ordinal) != true ||
            metadata.Element(ns + "authors")?.Value != "Shin EditorKit contributors" ||
            metadata.Element(ns + "icon")?.Value != "shin-editorkit.png" ||
            metadata.Element(ns + "readme")?.Value != "README.md")
            throw new InvalidDataException($"{id}: missing gallery metadata.");

        using var icon = ReadEntry(archive, "shin-editorkit.png");
        using var reader = new StreamReader(archive.GetEntry("README.md")!.Open());
        var readme = reader.ReadToEnd();
        if (!icon.GetBuffer().AsSpan(0, (int)icon.Length).SequenceEqual(File.ReadAllBytes("docs/shin-editorkit.png")) ||
            !readme.Contains(id, StringComparison.Ordinal) ||
            readme.ReplaceLineEndings() != File.ReadAllText(Path.Combine(project, "README.md")).ReplaceLineEndings())
            throw new InvalidDataException($"{id}: wrong gallery icon or README.");
    }

    private static void CheckSymbols(ZipArchive package, ZipArchive symbols, string stem, bool requireSources)
    {
        using var dll = ReadEntry(package, stem + ".dll");
        using var pe = new PEReader(dll);
        var entry = pe.ReadDebugDirectory().Single(e => e.Type == DebugDirectoryEntryType.CodeView);
        var codeView = pe.ReadCodeViewDebugDirectoryData(entry);
        using var pdb = ReadEntry(symbols, stem + ".pdb");
        using var provider = MetadataReaderProvider.FromPortablePdbStream(pdb);
        var reader = provider.GetMetadataReader();
        var pdbId = new BlobContentId(reader.DebugMetadataHeader!.Id);
        if (pdbId.Guid != codeView.Guid || pdbId.Stamp != entry.Stamp || reader.Documents.Count == 0)
            throw new InvalidDataException($"{stem}: debug symbols do not match the assembly.");
        var paths = reader.Documents.Select(d => reader.GetString(reader.GetDocument(d).Name));
        if (paths.Append(codeView.Path).Any(path => !path.Replace('\\', '/').StartsWith("/_/", StringComparison.Ordinal)))
            throw new InvalidDataException($"{stem}: debug information contains an unmapped source or build path.");
        if (requireSources && reader.Documents.Any(d => !reader.GetCustomDebugInformation(d)
                .Any(h => reader.GetGuid(reader.GetCustomDebugInformation(h).Kind) == EmbeddedSource)))
            throw new InvalidDataException($"{stem}: missing embedded source for a SHA-256 checkout.");
    }

    private static MemoryStream ReadEntry(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)!.Open();
        var data = new MemoryStream();
        stream.CopyTo(data);
        data.Position = 0;
        return data;
    }

    internal static XElement CheckFiles(ZipArchive archive, string id, string version, string[] payload)
    {
        var contents = archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal);
        string[] expected = [.. payload, "_rels/.rels", "[Content_Types].xml", id + ".nuspec",
            "package/services/metadata/core-properties/nuget.psmdcp"];
        if (!contents.SequenceEqual(expected.Order(StringComparer.Ordinal)) ||
            archive.Entries.Any(e => e.Length == 0))
            throw new InvalidDataException($"{id}: missing, empty or unexpected package contents.");
        using var spec = archive.GetEntry(id + ".nuspec")!.Open();
        var metadata = XElement.Load(spec).Elements().Single();
        var ns = metadata.Name.Namespace;
        if (metadata.Element(ns + "id")?.Value != id || metadata.Element(ns + "version")?.Value != version)
            throw new InvalidDataException($"{id}: invalid package identity.");
        return metadata;
    }
}
