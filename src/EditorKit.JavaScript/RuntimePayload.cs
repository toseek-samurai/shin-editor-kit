using System.Security.Cryptography;

namespace EditorKit.JavaScript;

// Shared by the pack inspector and the consuming SDK. A runtime update must
// explicitly review both the upstream hashes and the selected payload.
internal static class RuntimePayload
{
    public static string[] Platforms => ["osx-arm64", "linux-x64", "win-x64"];

    public static void CheckInstalledNode(string rid, string fingerprint)
    {
        // Signing a macOS .app with codesign --force --deep --sign - replaces
        // Node's embedded signature. Pin that exact output, never arbitrary signed
        // executables. The producer and archive inspector still require upstream bytes.
        if (rid == "osx-arm64" &&
            fingerprint == "2b0429206e93d775d65eb4e0f9eb3e8e236f57c738b8f140b96b41e80842d365")
            return;
        Check(rid, fingerprint);
    }

    public static void Check(string directory, string fingerprint)
    {
        string expected = directory switch
        {
            "osx-arm64" => "00009abc86306be56e75f49c92f0e121e4870cd8a57339fef2b341608680c2a3",
            "linux-x64" => "3360f333047e3c04a5dd5c6ece2452cc937ae661996390cdce3a6db5527da368",
            "win-x64" => "30373d5954db9d8bafcaabb221c0b69a5291d93553dd5c37beacc7e7293c8fbd",
            "common" => "f60d7ac0801ba187a8c91fc3e3b825a4bf606925a5e01d7eb11204243c10f9ca",
            _ => throw new InvalidDataException("Unknown runtime payload.")
        };
        if (fingerprint != expected)
            throw new InvalidDataException($"EditorKit TypeScript runtime: missing or changed files ({directory}).");
    }

    // Hash sorted relative paths and file hashes, independent of ZIP order and timestamps.
    public static string Fingerprint(IEnumerable<(string Path, Func<Stream> Open)> files)
    {
        using var result = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, open) in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            using var input = open();
            result.AppendData(System.Text.Encoding.UTF8.GetBytes(path + "\n"));
            result.AppendData(SHA256.HashData(input));
        }
        return Convert.ToHexStringLower(result.GetHashAndReset());
    }

    public static string Fingerprint(string root) => Fingerprint(
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(root, path).Replace('\\', '/'), (Func<Stream>)(() => File.OpenRead(path)))));
}
