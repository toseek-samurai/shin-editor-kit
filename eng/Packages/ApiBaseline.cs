namespace EditorKit.Packaging;

internal static class ApiBaseline
{
    private const string Version = "1.0.0-rc.5";

    // SHA-256 of the signed nuget.org archives. Their payloads were compared
    // with the published CI artifact (22cd59b), excluding the gallery signature.
    private static readonly Dictionary<string, string> Digests = new(StringComparer.Ordinal)
    {
        ["Shin.EditorKit.Avalonia"] = "7da2540462d0a887d1c89793c0ddca2e2fe14c472adfda746382d9f5abacf007",
        ["Shin.EditorKit.Core"] = "2786d849bf108a4744ffefc9d86b2926cf346926a3a1ead0ef9b84d963e3c711",
        ["Shin.EditorKit.CSharp"] = "83f6de3ee4e568afe90f62eb3e7ddd6489a03d230006f0bbfbdf37b4b4d79b7a",
        ["Shin.EditorKit.JavaScript"] = "64005a964a96c862f6114f390dcccb80694de33f527b847656e76d4ba0e70836",
        ["Shin.EditorKit.Json"] = "40f599da9ad409a8639f17821e4196671ae2cfcd72a84a990078e30fc0594997",
        ["Shin.EditorKit.Lsp"] = "49e52c18cbf75d6a07f6d881f16acac58989fc52bd3e0e6880d71ab7e137d18c",
        ["Shin.EditorKit.Markdown"] = "8da3826c5dc6a51f95a9750782588b59fd19ba2b9601dddd0940d333f74684c4",
        ["Shin.EditorKit.Sql"] = "56eb0ca4ebd2d4919e46f5a6d8d7af2997bf48f5baec86f51fc3045b66b783ce",
        ["Shin.EditorKit.Wpf"] = "3345c8936548eb1705ad8d5d99497d461c694e53b9fdcb6e983bba37d8521e2b",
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
