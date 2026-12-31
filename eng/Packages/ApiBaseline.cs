namespace EditorKit.Packaging;

internal static class ApiBaseline
{
    private const string Version = "1.0.0-rc.8";

    // SHA-256 of the signed nuget.org archives. Their payloads were compared
    // with the published CI artifact (65a23b6), excluding the gallery signature.
    private static readonly Dictionary<string, string> Digests = new(StringComparer.Ordinal)
    {
        ["Shin.EditorKit.Avalonia"] = "e19c81bafbee151f3dc7824c752c697b3016f3b87f73ee6bc9b893c5b6c12ba5",
        ["Shin.EditorKit.Core"] = "49af6bb208c601c0abd93200a68c1699720af51467746caa48844f7c5ec4660a",
        ["Shin.EditorKit.CSharp"] = "2ae23cf2bf29096c6cbb7f44096e1d618d037f0202e79946f2b47f7b26a1be88",
        ["Shin.EditorKit.JavaScript"] = "1d1c535d9789c56cca4898c9904e70b228a3ece7af37b88431c02bc7e0f055fe",
        ["Shin.EditorKit.Json"] = "17d0dd2fbd86d7910c3f70f6844620743a61b31779958fd95bb78ccf9a888cca",
        ["Shin.EditorKit.Lsp"] = "4f0c28eb4ef1482eea287d312f81fa094bf17ba6700fd1f71c8cbf030b93ddce",
        ["Shin.EditorKit.Markdown"] = "e22cfdb2a114c3db325133c65f3e77d29b07c8a5135c168be0e4858e2ec6511d",
        ["Shin.EditorKit.Sql"] = "938f1891edc68ecb0dde659a86ecd07de3094fbab396e87188c4bace4dabd2f4",
        ["Shin.EditorKit.Wpf"] = "c50f5d1349013e3704d24c6e9f6b24af353d584a971747d56bd9a147ebaa19bd",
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
