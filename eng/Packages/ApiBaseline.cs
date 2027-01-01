namespace EditorKit.Packaging;

internal static class ApiBaseline
{
    private const string Version = "1.0.0-rc.10";

    // SHA-256 of the signed nuget.org archives. Their payloads were compared
    // with the published CI artifact (5a62a8c), excluding the gallery signature.
    private static readonly Dictionary<string, string> Digests = new(StringComparer.Ordinal)
    {
        ["Shin.EditorKit.Avalonia"] = "233d003e3c1144af685a30cf61ccad2a562315c09a20a7449c4ffd811b6d7c5b",
        ["Shin.EditorKit.Core"] = "a80fca32b39ce58ba2e4704eaf8b886207f74f6e6745593975acacf8a8289c20",
        ["Shin.EditorKit.CSharp"] = "16b288e0e2fe15a58c6d5e994d699051a7e9e4c8572221c2391552c857615daf",
        ["Shin.EditorKit.JavaScript"] = "b872d1963bf23a375d16dc0a87277192a1b73236983335c2ea9a9ca7824d2602",
        ["Shin.EditorKit.Json"] = "22a1755ca21f371ad74955000fb1f952a59da9992b20d4d78e40f36b7ddb4899",
        ["Shin.EditorKit.Lsp"] = "fffda714a454a980e54834ce794546a2833e7d0e1157aff2cdc72a62c5f4b16a",
        ["Shin.EditorKit.Markdown"] = "f77f7b3306d04d61af11c3a2e880fa4f81e00a5c4f440315683da618dd3a4037",
        ["Shin.EditorKit.Sql"] = "66ef3e04880361f164fccb8db467ff03740f9223ddc376fabb536beaec375383",
        ["Shin.EditorKit.Wpf"] = "fc5fcf887fc1d0b68825907dd820606da8a38c8af5675b94b2e1c970f31c8ffe",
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
