namespace EditorKit.Packaging;

internal static class ApiBaseline
{
    private const string Version = "1.0.0-rc.11";

    // SHA-256 of the signed nuget.org archives. Their payloads were compared
    // with the published CI artifact (0eef2ee), excluding the gallery signature.
    private static readonly Dictionary<string, string> Digests = new(StringComparer.Ordinal)
    {
        ["Shin.EditorKit.Avalonia"] = "9c142b14b59fedefdfde84b8830bdd691768e6b6c51f78def84ae453d169e540",
        ["Shin.EditorKit.Core"] = "de962c0a500640bbfd6a9ad67ec5c0ef659c04bc25a03dc5b07cccc3d083ae05",
        ["Shin.EditorKit.CSharp"] = "986937a7e1e5aae9a3f327ca8c20f1997c9b532200cbc514af62fac2240e4994",
        ["Shin.EditorKit.JavaScript"] = "e4e88177486e64b9c6bd5e6bf55e10bb8fb8a80006fb37d7174e2f03395be415",
        ["Shin.EditorKit.Json"] = "c9d4ea51a2e3c52cfc800d1e837c13102006b8095b5d9f6278eeb8c0bc6da91c",
        ["Shin.EditorKit.Lsp"] = "cb27c39692ba4320d80c20a95311aadfaaea5fa744c2c053c2947de116990350",
        ["Shin.EditorKit.Markdown"] = "03a450ce27968c7bf27c3c5776262cf6d126ad2865e80042a141a2c2036e1391",
        ["Shin.EditorKit.Sql"] = "218d3a7e457e582fa6ae588e0442a9143bd3d401f7cefb9316f953d671a3f908",
        ["Shin.EditorKit.Wpf"] = "28952e0e7473a19d3250a18836e617416d035b4b8049576fdfe04b23dde189b2",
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
