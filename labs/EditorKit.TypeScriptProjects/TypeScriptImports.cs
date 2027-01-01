using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Files;
using EditorKit.JavaScript;

namespace EditorKit.TypeScriptProjects;

/// <summary>One file per direction. For callers, Site identifies the first matching import.</summary>
public sealed record ImportLink(string Path, FileMatch? Site);

/// <summary>Short-lived planning worker over indexed scripts and virtual configuration only.</summary>
public sealed class TypeScriptImports : IFileImports
{
    public bool IsConfiguration(string path) => TypeScriptSettings.IsConfig(path);

    public bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".ts" or ".tsx" or ".js" or ".jsx" or ".cjs" or ".mjs" or ".cts" or ".mts";

    public Task<ImmutableArray<ImportEdit>> PlanAsync(string source, string target,
        IReadOnlyDictionary<string, string> inputs, CancellationToken token) =>
        InspectAsync(source, target, false, inputs.Keys, inputs,
            row => new ImportEdit(row[0].GetString()!, row[1].GetInt32(), row[2].GetString()!, row[3].GetString()!), token);

    /// <summary>Direct project files only, including the current unsaved working copies.</summary>
    public async Task<ImmutableArray<ImportLink>> LinkedFilesAsync(FileProject project, string source,
        bool reverse, CancellationToken token = default)
    {
        var scope = await project.ReadImportScopeAsync(this, source, reverse, token);
        var paths = await InspectAsync(source, null, reverse, scope.Paths, scope.Inputs, row =>
        {
            string path = row[0].GetString()!;
            return new ImportLink(path, reverse ? scope.Location(path, row[1].GetInt32(), row[2].GetInt32(),
                row[3].GetInt32(), row[4].GetInt32()) : null);
        }, token);
        if (!scope.IsCurrent(project)) throw new IOException("Project changed. Refresh dependencies.");
        return paths;
    }

    private Task<ImmutableArray<T>> InspectAsync<T>(string source, string? target, bool reverse,
        IEnumerable<string> paths, IReadOnlyDictionary<string, string> inputs,
        Func<JsonElement, T> convert, CancellationToken token) => Task.Run(async () =>
    {
        var settings = new TypeScriptSettings(inputs);
        using var worker = new TypeScriptWorker(() =>
        {
            _ = TypeScriptRuntime.CreateProvider();
            string root = Path.Combine(AppContext.BaseDirectory, "EditorKit-TypeScript");
            var start = TypeScriptWorker.StartInfo(Path.Combine(root, OperatingSystem.IsWindows() ? "node.exe" : "node"),
                Path.Combine(root, "common", "lib", "typescript.js"),
                TypeScriptSettings.Script("ModuleSettings.cjs") + "\n" + TypeScriptSettings.Script("FileImports.cjs"));
            var init = JsonSerializer.SerializeToUtf8Bytes(new { source, target, reverse, paths = paths.Where(Supports), configs = settings.Files });
            if (init.Length > 1024 * 1024) throw new InvalidDataException("Module catalog too large.");
            return (start, init);
        });

        var results = ImmutableArray.CreateBuilder<T>();
        var batch = new Dictionary<string, string>();
        int size = 0;
        foreach (var (path, text) in inputs)
        {
            if (!Supports(path)) continue;
            token.ThrowIfCancellationRequested();
            if (batch.Count > 0 && size + text.Length > 145_000) await Flush();
            batch.Add(path, text);
            size += text.Length;
        }
        if (batch.Count > 0) await Flush();
        return results.ToImmutable();

        async Task Flush()
        {
            var result = await worker.SendAsync(null, _ => JsonSerializer.SerializeToUtf8Bytes(batch), token).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Array)
                throw new IOException("Cannot verify imports or tsconfig mappings.");
            foreach (var row in result.EnumerateArray())
            {
                if (results.Count >= 4096) throw new IOException("Too many import results.");
                results.Add(convert(row));
            }
            batch.Clear();
            size = 0;
        }
    }, token);
}
