using System.Runtime.InteropServices;

namespace EditorKit.JavaScript;

/// <summary>Resolves the optional Shin.EditorKit.TypeScript.Runtime package relative to the executable.
/// Does not search PATH, read user settings, or install tools at runtime.</summary>
public static class TypeScriptRuntime
{
    /// <summary>Create a checker for the running platform. Supply any host globals as virtual
    /// declaration files. Packaged library types are opt-in: "lodash" and "dayjs". Create once
    /// off the UI thread and reuse. This method checks the payload but does not start Node.</summary>
    public static TypeScriptOutputProvider CreateProvider(IReadOnlyDictionary<string, string>? declarations = null,
        params string[] typeLibraries)
    {
        var rid = RuntimeInformation.RuntimeIdentifier;
        if (!RuntimePayload.Platforms.Contains(rid, StringComparer.Ordinal))
            throw new PlatformNotSupportedException("No packaged TypeScript runtime for this platform.");

        string root = Path.Combine(AppContext.BaseDirectory, "EditorKit-TypeScript");
        string common = Path.Combine(root, "common");
        string node = OperatingSystem.IsWindows() ? "node.exe" : "node";
        string native = OperatingSystem.IsWindows() ? "tsc.exe" : "tsc";
        RuntimePayload.Check(rid, RuntimePayload.Fingerprint(new[] { node, "Node-LICENSE.txt", native, "lib.d.ts", "tsc-LICENSE.txt", "tsc-NOTICE.txt" }
            .Select(file => (file, (Func<Stream>)(() => File.OpenRead(Path.Combine(root, file)))))));
        RuntimePayload.Check("common", RuntimePayload.Fingerprint(common));

        var types = declarations == null ? new Dictionary<string, string>(StringComparer.Ordinal) :
            new Dictionary<string, string>(declarations, StringComparer.Ordinal);
        foreach (string library in typeLibraries.Distinct(StringComparer.Ordinal))
        {
            var package = library switch
            {
                "lodash" => "@types/lodash",
                "dayjs" => "dayjs",
                _ => throw new ArgumentException("Unknown packaged type library.", nameof(typeLibraries))
            };
            string modules = Path.Combine(common, "types");
            foreach (string file in Directory.EnumerateFiles(Path.Combine(modules, package), "*.d.ts", SearchOption.AllDirectories))
                types.Add("node_modules/" + Path.GetRelativePath(modules, file).Replace('\\', '/'), File.ReadAllText(file));
        }
        return new(Path.Combine(root, node), Path.Combine(common, "lib", "typescript.js"), types)
            { NativeCompiler = Path.Combine(root, native) };
    }
}
