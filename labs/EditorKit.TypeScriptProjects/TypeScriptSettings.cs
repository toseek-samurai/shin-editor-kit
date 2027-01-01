namespace EditorKit.TypeScriptProjects;

/// <summary>Explicit virtual config inputs. The SDK cannot discover files on the host.</summary>
public sealed class TypeScriptSettings
{
    internal Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public static bool IsConfig(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("tsconfig.", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal);
    }

    public TypeScriptSettings(IEnumerable<KeyValuePair<string, string>> files)
    {
        int length = 0;
        foreach (var (path, text) in files)
        {
            if (!IsConfig(path)) continue;
            if (path.Contains('\\') || path.Split('/').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException("Expected a project-relative tsconfig path.");
            if (Files.Count >= 64 || text.Length > 96_000 - length)
                throw new InvalidDataException("Too many TypeScript settings for a single project.");
            length += text.Length;
            Files.Add(path, text);
        }
    }

    internal static string Script(string name)
    {
        using var reader = new StreamReader(typeof(TypeScriptSettings).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }
}
