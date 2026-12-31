using System.Security.Cryptography;

namespace EditorKit.JavaScript;

// Shared by the pack inspector and the consuming SDK. A runtime update must
// explicitly review both the upstream hashes and the selected payload.
internal static class RuntimePayload
{
    public static string[] Platforms => ["osx-arm64", "linux-x64", "win-x64"];

    public static void Check(string directory, string fingerprint)
    {
        string expected = directory switch
        {
            "osx-arm64" => "dc316f54eb49629e50a02d173706df298992e6c41c7b36681d73076411942068",
            "linux-x64" => "cdb9dbebbf2dd59f43d523e174bbab6d1ca5c15ecb5e32656427ad7996db3280",
            "win-x64" => "dfb4cd0f83f07c24cf3640591f27940860cd9b41d3dac9c7c0b0136470585c62",
            "common" => "1bd971e865f096bb75e7d876747b9350f55f3b31c120c83a63253edb4705932d",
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
