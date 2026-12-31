using EditorKit.JavaScript;
using System.Formats.Tar;
using System.IO.Compression;
using System.Xml.Linq;
using static EditorKit.Packaging.VerifiedInputs;

namespace EditorKit.Packaging;

// Only the candidate producer downloads tools. Neither NuGet restore targets
// nor the installed editor contact a registry or run an installer.
internal static class TypeScriptAssets
{
    public const string Id = "Shin.EditorKit.TypeScript.Runtime";
    public const string Node = "24.24.0";
    public const string Compiler = "5.9.3";
    public const string Native = "7.1.2";
    public const string Target = $"eng/TypeScriptRuntime/{Id}.targets";
    private static string[] Platforms => RuntimePayload.Platforms;

    // Upstream SHASUMS256 and npm dist.integrity values are pinned, not fetched
    // alongside the downloads. Changes to either inputs or hashes require review.
    private static readonly Dictionary<string, (string Name, string Digest)> Nodes = new()
    {
        ["osx-arm64"] = ("darwin-arm64.tar.gz", "a729e07b7a04780eaf657544ab0a6d6c25a64a06f835cbc4caf50d9fe4126e14"),
        ["linux-x64"] = ("linux-x64.tar.gz", "dde10a3a9dc4b3a942ecd0aef322dd9ed3ad869eebe7988cfba8101efd6ea937"),
        ["win-x64"] = ("win-x64.zip", "97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc")
    };

    public static async Task PrepareAsync(string root)
    {
        foreach (var (rid, (name, hash)) in Nodes)
        {
            string archive = $"node-v{Node}-{name}";
            var file = await FetchAsync($"https://nodejs.org/dist/v{Node}/{archive}", Convert.FromHexString(hash));
            string prefix = archive[..archive.IndexOf('.', $"node-v{Node}-".Length)] + "/";
            Extract(file, root, path =>
            {
                if (path == prefix + "LICENSE") return $"{rid}/Node-LICENSE.txt";
                if (path == prefix + (rid == "win-x64" ? "node.exe" : "bin/node"))
                    return $"{rid}/{Executable(rid)}";
                return null;
            });
        }

        await NativeCompilerAsync(root);
        var compiler = await FetchAsync($"https://registry.npmjs.org/typescript/-/typescript-{Compiler}.tgz",
            Convert.FromBase64String("jl1vZzPDinLr9eUt3J/t7V6FgNEw9QjvBPdysz9KfQDD41fQrC2Y4vKQdiaUpFT4bXlb1RHhLpp8wtm6M5TgSw=="));
        Extract(compiler, root, name => name switch
        {
            "package/LICENSE.txt" => "common/notices/typescript-LICENSE.txt",
            "package/ThirdPartyNoticeText.txt" => "common/notices/typescript-NOTICE.txt",
            "package/lib/typescript.js" => "common/lib/typescript.js",
            _ when name.StartsWith("package/lib/", StringComparison.Ordinal) && IsLibrary(name[12..]) =>
                "common/lib/" + name[12..],
            _ => null
        });

        var lodash = await FetchAsync("https://registry.npmjs.org/@types/lodash/-/lodash-4.17.28.tgz",
            Convert.FromBase64String("2iP9dTMtHQOGZq086o7CyIVz5h3hCS7xqG1dZg3hfbxqcB5/ZaFD+vOp9ebR8YlbCQr84OQjBiv/qgITjHSrYA=="));
        Extract(lodash, root, name => name switch
        {
            "lodash/LICENSE" => "common/notices/lodash-types-LICENSE.txt",
            _ when name.StartsWith("lodash/", StringComparison.Ordinal) && IsLodash(name[7..]) =>
                "common/types/@types/lodash/" + name[7..],
            _ => null
        });
        var dayjs = await FetchAsync("https://registry.npmjs.org/dayjs/-/dayjs-1.11.23.tgz",
            Convert.FromBase64String("QDTCU0M0MxR3hQfnlDJfwekQiaanm1ubOD231u73WBckQ/fsamwRLiE2GBz6D3a/xF1NgfiDLJjXBa1hYOYTtQ=="));
        Extract(dayjs, root, name => name switch
        {
            "package/LICENSE" => "common/notices/dayjs-LICENSE.txt",
            "package/index.d.ts" or "package/locale/types.d.ts" or "package/plugin/utc.d.ts" =>
                "common/types/dayjs/" + name[8..],
            _ => null
        });
    }

    private static async Task NativeCompilerAsync(string root)
    {
        var api = await FetchAsync($"https://registry.npmjs.org/typescript/-/typescript-{Native}.tgz",
            Convert.FromBase64String("cdQgy9zeZD9/O33DgeCRmRCC2Krndfwy28I/iE3smiIe94nXIxVHOHTWDa/uVFOXVjsUlc6IWAgtn7cGAVIEog=="));
        Extract(api, root, name => name switch
        {
            "package/LICENSE" => "common/notices/ts7-LICENSE.txt",
            "package/NOTICE.txt" => "common/notices/ts7-NOTICE.txt",
            "package/vendor/vscode-jsonrpc/License.txt" => "common/notices/jsonrpc-LICENSE.txt",
            "package/package.json" or "package/lib/getExePath.js" or "package/lib/version.cjs" or
            "package/vendor/vscode-jsonrpc/package.json" => "common/ts7/" + name[8..],
            _ when name.EndsWith(".js", StringComparison.Ordinal) &&
                (name.StartsWith("package/dist/", StringComparison.Ordinal) ||
                 name.StartsWith("package/enums/", StringComparison.Ordinal) ||
                 name.StartsWith("package/vendor/vscode-jsonrpc/", StringComparison.Ordinal)) =>
                "common/ts7/" + name[8..],
            _ => null
        });

        (string Rid, string Package, string Digest)[] inputs =
        [
            ("osx-arm64", "darwin-arm64", "ROVgh8dtipoZEPF/9iT0KXjmSYYqEvJkE0lZ04hCOXuJM7aaZk/cqorkjTTxTg5flNNmgTkinIMKLso7xsqQAA=="),
            ("linux-x64", "linux-x64", "LSv/JtN5OWFCbptROBUlqgGaYF1f7oF8jDCvrZiGIUQJZZEfCWI6QPVzV3L/o8at0PavPSzrjVhfUPdpJvg0cg=="),
            ("win-x64", "win32-x64", "SNVdGaIOq1Ju3DwgbFp6ZgO3mLjR2Glav8VZkTVcfl3yrVVnU5XXKHLHzSNuuQzh/eB72A/+ekqeJ3vr8ofvgQ==")
        ];
        foreach (var (rid, platform, digest) in inputs)
        {
            string name = $"typescript-{platform}";
            var file = await FetchAsync($"https://registry.npmjs.org/@typescript/{name}/-/{name}-{Native}.tgz",
                Convert.FromBase64String(digest));
            string binary = rid == "win-x64" ? "tsc.exe" : "tsc";
            Extract(file, root, entry => entry switch
            {
                "package/LICENSE" => $"{rid}/tsc-LICENSE.txt",
                "package/NOTICE.txt" => $"{rid}/tsc-NOTICE.txt",
                // tsc checks for its bundled root before accepting an API session.
                "package/lib/lib.d.ts" => $"{rid}/lib.d.ts",
                _ when entry == "package/lib/" + binary => $"{rid}/{binary}",
                // The standard declarations are platform independent. Keep one verified copy.
                _ when rid == "osx-arm64" && entry.StartsWith("package/lib/", StringComparison.Ordinal)
                    && IsLibrary(entry[12..]) => "common/ts7/lib/" + entry[12..],
                _ => null
            });
        }
    }

    public static async Task StageAsync(string stage)
    {
        string root = Path.Combine(stage, "tools");
        await PrepareAsync(root);
        foreach (var directory in Platforms.Append("common"))
            RuntimePayload.Check(directory, RuntimePayload.Fingerprint(Path.Combine(root, directory)));

        var notices = new[]
        {
            $"Node.js {Node}: https://nodejs.org/dist/v{Node}/",
            $"TypeScript {Compiler}: https://registry.npmjs.org/typescript",
            $"TypeScript {Native} compiler and API: https://registry.npmjs.org/typescript",
            "@types/lodash 4.17.28: https://registry.npmjs.org/@types/lodash",
            "Day.js 1.11.23 (types): https://registry.npmjs.org/dayjs"
        };
        var contents = Directory.GetFiles(Path.Combine(root, "common", "notices"))
            .Concat(Platforms.Select(rid => Path.Combine(root, rid, "Node-LICENSE.txt")))
            .Concat(Platforms.SelectMany(rid => Directory.GetFiles(Path.Combine(root, rid), "tsc-*.txt")))
            .Order(StringComparer.Ordinal).Select(File.ReadAllText).Distinct(StringComparer.Ordinal);
        File.WriteAllText(Path.Combine(stage, "THIRD-PARTY-NOTICES.txt"), string.Join('\n', notices) + "\n\n" +
            string.Join("\n\n", contents));
    }

    public static XElement Inspect(string file, string version)
    {
        using var archive = ZipFile.OpenRead(file);
        const string target = $"buildTransitive/{Id}.targets";
        var expected = new List<string> { "README.md", "shin-editorkit.png", target, "THIRD-PARTY-NOTICES.txt" };
        foreach (var folder in Platforms.Append("common"))
        {
            var prefix = $"tools/{folder}/";
            var files = archive.Entries.Where(x => x.FullName.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            RuntimePayload.Check(folder, RuntimePayload.Fingerprint(files.Select(e =>
                (e.FullName[prefix.Length..], (Func<Stream>)e.Open))));
            expected.AddRange(files.Select(f => f.FullName));
        }
        var metadata = PackageSet.CheckFiles(archive, Id, version, [.. expected]);
        PackageSet.CheckGallery(archive, metadata, Id, "eng/TypeScriptRuntime");
        if (metadata.Element(metadata.Name.Namespace + "license")?.Value != "THIRD-PARTY-NOTICES.txt")
            throw new InvalidDataException("Missing third-party license metadata.");
        using var installed = new StreamReader(archive.GetEntry(target)!.Open());
        if (installed.ReadToEnd().ReplaceLineEndings() != File.ReadAllText(Target).ReplaceLineEndings())
            throw new InvalidDataException("Unexpected runtime build target.");
        return metadata;
    }

    public static string Executable(string rid) => rid == "win-x64" ? "node.exe" : "node";

    public static bool IsLibrary(string name) =>
        (name.StartsWith("lib.es", StringComparison.Ordinal) || name.StartsWith("lib.decorators", StringComparison.Ordinal)) &&
        name.EndsWith(".d.ts", StringComparison.Ordinal) && !name.Contains(".full.", StringComparison.Ordinal) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '.');

    public static bool IsLodash(string name) => name == "index.d.ts" ||
        name.StartsWith("common/", StringComparison.Ordinal) && name.EndsWith(".d.ts", StringComparison.Ordinal) &&
        name[7..].All(c => char.IsAsciiLetter(c) || c == '.');

    private static void Extract(string archive, string root, Func<string, string?> select)
    {
        if (archive.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                if (select(entry.FullName) is not { } name) continue;
                using var source = entry.Open();
                Copy(name, source);
            }
            return;
        }
        using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        while (reader.GetNextEntry() is { } entry)
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile &&
                select(entry.Name) is { } name && entry.DataStream != null)
                Copy(name, entry.DataStream);

        void Copy(string name, Stream source)
        {
            string path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var output = new FileStream(path, FileMode.CreateNew);
            source.CopyTo(output);
        }
    }
}
