namespace EditorKit.Packaging;

internal static class ApiBaseline
{
    private const string Version = "1.0.0-rc.9";

    // SHA-256 of the signed nuget.org archives. Their payloads were compared
    // with the published CI artifact (2791ada), excluding the gallery signature.
    private static readonly Dictionary<string, string> Digests = new(StringComparer.Ordinal)
    {
        ["Shin.EditorKit.Avalonia"] = "ab3303dcf4adad1c6046d6ced3ecd34550ae1103c9fe6a61db2800de395e9b83",
        ["Shin.EditorKit.Core"] = "3ffb8d90b05dafe74220dd20b23839c0b8a88e825e50232fa20f35744dc6dcf3",
        ["Shin.EditorKit.CSharp"] = "5ef2aab3522a7fc0cebff6b710e0b30aa4d46cbd0e4278dc3f73542891e84ea2",
        ["Shin.EditorKit.JavaScript"] = "8214e6399604702fcc1df6cc2be374682d24bcb96493bdd08673a71692a52af5",
        ["Shin.EditorKit.Json"] = "631dc60afe7ddc8f6fb0b43b0c92895722fff87a0926bbe571f9a29795bbfcb4",
        ["Shin.EditorKit.Lsp"] = "605fddd663035bdd167c3f90dd512392eedbc8c3cb3d237ff475665aa7023495",
        ["Shin.EditorKit.Markdown"] = "ca018efeb822642b917a490e46e9a6b8fbf8c1b543dfcea09d3c1d30faa24746",
        ["Shin.EditorKit.Sql"] = "64b71051adaadc35c94eda61c46ca77db76fb75804046e907c0186793824abf5",
        ["Shin.EditorKit.Wpf"] = "f9837d7a0185894f7ee2b81bb48f733fa1655156dd0496510e2b97835bda5a1f",
    };

    public static async Task<string[]> PrepareAsync(string directory, IEnumerable<string> libraries)
    {
        if (!Digests.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(libraries))
            throw new InvalidDataException("Review API baseline coverage for the changed library set.");

        foreach (var (id, digest) in Digests)
        {
            var archive = $"{id}.{Version}.nupkg";
            var url = $"https://api.nuget.org/v3-flatcontainer/{id}/{Version}/{archive}".ToLowerInvariant();
            await VerifiedInputs.FetchAsync(url, Convert.FromHexString(digest), Path.Combine(directory, archive));
        }
        return [$"-p:EditorKitBaselineDirectory={directory}", $"-p:EditorKitBaselineVersion={Version}"];
    }
}
