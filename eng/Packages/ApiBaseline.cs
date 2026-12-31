namespace EditorKit.Packaging;

internal static class ApiBaseline
{
    private const string Version = "1.0.0-rc.7";

    // SHA-256 of the signed nuget.org archives. Their payloads were compared
    // with the published CI artifact (2950ffb), excluding the gallery signature.
    private static readonly Dictionary<string, string> Digests = new(StringComparer.Ordinal)
    {
        ["Shin.EditorKit.Avalonia"] = "d53f49e3715fd13e358c7e88af6733c7eafc62ec475650d198876c48bcb448fb",
        ["Shin.EditorKit.Core"] = "fc1c070c46a74835b9de94ba3a59398b2360ff27955af444a75a28458c3b7e41",
        ["Shin.EditorKit.CSharp"] = "b66ea3e274d766eb84eeaa645dd28f6dec894a2a0a13ec67582dd883b209a016",
        ["Shin.EditorKit.JavaScript"] = "19407718f617e1885ece8bf370a537f35db9435cac922e032e68d7f45b2be791",
        ["Shin.EditorKit.Json"] = "36c8f545e34a3a53b0b3fe09b98bd6abf24aabeb7cb8729f7d9c42600d55ce56",
        ["Shin.EditorKit.Lsp"] = "5a2c2e75042759f05e202982c36ec5b6dcdeb98ff1a5b7bf26c1d721b4c8aff7",
        ["Shin.EditorKit.Markdown"] = "2a89fd0e93b25707abf54cdcd68f761372b449423b8757b11a0fa65d770c1548",
        ["Shin.EditorKit.Sql"] = "65830851c9d0d58eaa270e4472372cf1ce5c06f3934332f71ee9b55f38298c76",
        ["Shin.EditorKit.Wpf"] = "1a597df3f9ce86aefaa984567a217d02bdd7f32a3c2de1775b28ad4002c5b809",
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
