namespace EditorKit.Packaging;

internal static class ApiBaseline
{
    private const string Version = "1.0.0-rc.6";

    // SHA-256 of the signed nuget.org archives. Their payloads were compared
    // with the published CI artifact (ac6dcaa), excluding the gallery signature.
    private static readonly Dictionary<string, string> Digests = new(StringComparer.Ordinal)
    {
        ["Shin.EditorKit.Avalonia"] = "685ebc172d1c0c8a07b99a866ade8ea4d9ad23f9c175d91f46ba246e6d8582f4",
        ["Shin.EditorKit.Core"] = "8c16e447846f3254b116a818e839d5135940a95f3a996c04a1e67e0b1f724218",
        ["Shin.EditorKit.CSharp"] = "ce1a3e3322f94e2418cdad829f124b81ebce99adfded3b082e4ab612e1d0085f",
        ["Shin.EditorKit.JavaScript"] = "04a762aa69acbbd29483057c62aa446fb2effb26f40ade633e0919b2de20871d",
        ["Shin.EditorKit.Json"] = "76efae5eb86f55f575686b38e2dc077aca83b4d8c2d564483b168867bacd9bab",
        ["Shin.EditorKit.Lsp"] = "b9fd5dd975d12b2fb66b36f4a14c4c587d92bec482f7662575342206e62b6896",
        ["Shin.EditorKit.Markdown"] = "194f71dffd6e6b218bbcffdc9c4c6d456f2b208e77f0e86ca1081a23ceb56f36",
        ["Shin.EditorKit.Sql"] = "8a482ff07372b3bdc6bdd2dc3e87d1ab5cd1eb2fbf734b6693f9bccf5954ee44",
        ["Shin.EditorKit.Wpf"] = "80fee445864f9094662a1c920acebbf3ff20d8626d2cff2458ce176ab73ff085",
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
