using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace EditorKit.Packaging;

internal static class Consumers
{
    public static void Check(PackageSet packages, int? soakSeconds)
    {
        var temp = Directory.CreateTempSubdirectory("EditorKit-hosts-");
        try
        {
            var root = temp.FullName;
            var config = Configure(root, packages);
            Run("tests/EditorKit.Tests", root, config, packages);
            Run("samples/EditorKit.Playground", root, config, packages);
            if (OperatingSystem.IsWindows())
            {
                CopySources("samples/Shared", Path.Combine(root, "Shared"));
                Run("samples/EditorKit.WpfProbe", root, config, packages);
                Run("samples/EditorKit.WinForms", root, config, packages);
            }
            if (soakSeconds is not null)
                Run("benchmarks/EditorKit.TypeScriptSoak", root, config, packages, soakSeconds);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static string Configure(string root, PackageSet packages)
    {
        File.Copy("global.json", Path.Combine(root, "global.json"));
        var versions = XElement.Load("Directory.Packages.props");
        versions.Add(new XElement("ItemGroup", packages.Ids.Select(id =>
            new XElement("PackageVersion", new XAttribute("Include", id), new XAttribute("Version", $"[{packages.Version}]")))));
        versions.Save(Path.Combine(root, "Directory.Packages.props"));

        // Do not inherit repository build targets, user feeds or previously installed previews.
        var config = Path.Combine(root, "NuGet.Config");
        var settings = XElement.Parse("""
            <configuration>
              <packageSources>
                <clear />
                <add key="candidate" />
                <add key="dependencies" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="candidate">
                  <package pattern="Shin.EditorKit.*" />
                  <!-- Fail locally if an old, unpublished ID slips back into the graph. -->
                  <package pattern="EditorKit.*" />
                </packageSource>
                <packageSource key="dependencies"><package pattern="*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        settings.Element("packageSources")!.Elements("add").First().SetAttributeValue("value", packages.Feed);
        settings.Save(config);
        return config;
    }

    private static void Run(string source, string root, string config, PackageSet packages, int? soakSeconds = null)
    {
        var name = Path.GetFileName(source);
        var host = Path.Combine(root, name);
        Console.WriteLine($"Testing {name} from NuGet packages");
        CopySources(source, host);
        var project = XElement.Load(Path.Combine(source, name + ".csproj"));
        project.AddFirst(XElement.Parse("""
            <PropertyGroup>
              <TargetFramework>net10.0</TargetFramework>
              <ImplicitUsings>enable</ImplicitUsings>
              <Nullable>enable</Nullable>
              <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              <AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>
            </PropertyGroup>
            """));
        var expected = new HashSet<string> { "Shin.EditorKit.Core" };
        bool runtime = packages.IncludesRuntime && (name == "EditorKit.Tests" || soakSeconds is not null);
        if (soakSeconds is not null)
        {
            // The standalone benchmark already references both packages. Use the isolated central pins.
            project.Descendants("PackageVersion").Remove();
            expected.Add("Shin.EditorKit.JavaScript");
            expected.Add(TypeScriptAssets.Id);
        }
        else if (runtime)
        {
            expected.Add(TypeScriptAssets.Id);
            project.Add(new XElement("ItemGroup",
                new XElement("PackageReference", new XAttribute("Include", TypeScriptAssets.Id))));
            project.Add(new XElement("PropertyGroup",
                new XElement("DefineConstants", "$(DefineConstants);EDITORKIT_BUNDLED_TYPESCRIPT")));
        }
        foreach (var reference in project.Descendants("ProjectReference").ToList())
        {
            var assembly = Path.GetFileNameWithoutExtension(reference.Attribute("Include")!.Value);
            if (assembly == "EditorKit.Orbit")
            {
                // Orbit is host code, not a distributable library.
                CopySources("samples/EditorKit.Orbit", host);
                reference.Remove();
                continue;
            }
            var id = "Shin." + assembly;
            expected.Add(id);
            reference.ReplaceWith(new XElement("PackageReference", new XAttribute("Include", id)));
        }
        var path = Path.Combine(host, name + ".csproj");
        project.Save(path);
        Dotnet.Run("build", path, "-c", "Release", "--disable-build-servers", "-nr:false",
            $"-p:RestoreConfigFile={config}", $"-p:RestorePackagesPath={Path.Combine(root, "packages")}");
        CheckAssets(Path.Combine(host, "obj", "project.assets.json"), expected, packages);
        var framework = project.Descendants("TargetFramework").Last().Value;
        string output = Path.Combine(host, "bin", "Release", framework);
        if (Directory.Exists(Path.Combine(output, "EditorKit-TypeScript")) != runtime)
            throw new InvalidDataException($"Unexpected runtime selection for {name}.");
        if (name == "EditorKit.Tests")
        {
            Dotnet.Run("test", "--project", path, "-c", "Release", "--no-build", "--no-restore");
            RunBoundedSqlTests(output);
            if (runtime) VerifyPublished(path, root);
        }
        else
        {
            Dotnet.Run(Path.Combine(output, name + ".dll"),
                soakSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "--smoke");
        }
    }

    private static void RunBoundedSqlTests(string output)
    {
        // The previous escaped-literal regression could exhaust the heap even on a short draft.
        // Constrain only this consumer process, not restore, compilation or the TypeScript worker.
        Console.WriteLine("Repeating installed SQL, plan and template tests with a 256 MiB managed heap.");
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = output, UseShellExecute = false };
        start.Environment["DOTNET_GCHeapHardLimit"] = "10000000"; // Hex, in bytes.
        start.ArgumentList.Add("EditorKit.Tests.dll");
        start.ArgumentList.Add("-failSkips");
        string[] suites = ["EditorKit.Tests.SqlTests", "EditorKit.Tests.PostgresPlanTests", "EditorKit.Tests.TemplateTests"];
        foreach (var suite in suites)
        {
            start.ArgumentList.Add("-class");
            start.ArgumentList.Add(suite);
        }
        string report = Path.Combine(output, "sql-limited.xml");
        start.ArgumentList.Add("-result-xml");
        start.ArgumentList.Add(report);
        using var process = Process.Start(start)!;
        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException("Bounded SQL tests did not finish.");
        }
        if (process.ExitCode != 0) throw new InvalidOperationException("Bounded SQL tests failed.");
        var classes = XDocument.Load(report).Descendants("test").Select(t => (string?)t.Attribute("type"));
        if (suites.Except(classes, StringComparer.Ordinal).Any())
            throw new InvalidDataException("Bounded SQL verification missed a test class.");
    }

    private static void VerifyPublished(string project, string root)
    {
        string published = Path.Combine(root, "published consumer");
        Dotnet.Run("publish", project, "-c", "Release", "--no-restore", "--no-build", "-o", published,
            $"-p:RestorePackagesPath={Path.Combine(root, "packages")}");
        RunCheckerTests(published);
        if (!OperatingSystem.IsMacOS()) return;

        // Keep native code in code slots. Managed files are sealed as resources;
        // relative links preserve the published layout without relying on xattrs.
        var bundle = Path.Combine(root, "EditorKit Probe.app");
        var contents = Directory.CreateDirectory(Path.Combine(bundle, "Contents")).FullName;
        var mac = Directory.CreateDirectory(Path.Combine(contents, "MacOS")).FullName;
        var helpers = Directory.CreateDirectory(Path.Combine(contents, "Helpers")).FullName;
        var resources = Path.Combine(contents, "Resources");
        RunTool("/bin/cp", "-R", published, resources);
        File.Move(Path.Combine(resources, "EditorKit.Tests"), Path.Combine(mac, "EditorKit.Tests"));
        string[] binaries = ["node", "tsc"];
        foreach (var binary in binaries)
        {
            var path = Path.Combine(resources, "EditorKit-TypeScript", binary);
            File.Move(path, Path.Combine(helpers, binary));
            File.CreateSymbolicLink(path, "../../Helpers/" + binary);
        }
        // Go resolves the executable before looking for its bundled library marker.
        File.CreateSymbolicLink(Path.Combine(helpers, "lib.d.ts"), "../Resources/EditorKit-TypeScript/lib.d.ts");
        foreach (var path in Directory.GetFileSystemEntries(resources))
        {
            var name = Path.GetFileName(path);
            var link = Path.Combine(mac, name);
            var target = "../Resources/" + name;
            if (Directory.Exists(path)) Directory.CreateSymbolicLink(link, target);
            else File.CreateSymbolicLink(link, target);
        }
        File.WriteAllText(Path.Combine(contents, "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>CFBundleExecutable</key><string>EditorKit.Tests</string>
              <key>CFBundleIdentifier</key><string>org.editorkit.probe</string>
              <key>CFBundlePackageType</key><string>APPL</string>
            </dict></plist>
            """);
        RunTool("/usr/bin/codesign", "--force", "--sign", "-", bundle);
        RunTool("/usr/bin/codesign", "--verify", "--deep", "--strict", bundle);
        foreach (var binary in binaries)
            RunTool("/usr/bin/cmp", Path.Combine(published, "EditorKit-TypeScript", binary), Path.Combine(helpers, binary));
        RunCheckerTests(mac);

        static void RunTool(string path, params string[] arguments)
        {
            var info = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info)!;
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException($"macOS runtime probe failed: {path}.");
        }
    }

    private static void RunCheckerTests(string published)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = published, UseShellExecute = false };
        start.ArgumentList.Add("EditorKit.Tests.dll");
        start.ArgumentList.Add("-class");
        start.ArgumentList.Add("EditorKit.Tests.TypeScriptOutputTests");
        start.ArgumentList.Add("-failSkips");
        start.Environment["PATH"] = "";
        foreach (var name in new[] { "EDITORKIT_TEST_NODE", "EDITORKIT_TEST_TYPESCRIPT", "NODE_PATH" })
            start.Environment.Remove(name);
        // Node must not inherit options from the embedding process.
        start.Environment["NODE_OPTIONS"] = "--invalid-editorkit-parent-option";
        using var process = Process.Start(start)!;
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException("App-local TypeScript checker failed after publish.");
    }

    private static void CopySources(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            if (Path.GetExtension(file) is ".cs" or ".axaml")
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        var assets = Path.Combine(from, "Assets");
        if (!Directory.Exists(assets)) return;
        foreach (var file in Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(file, path);
        }
    }

    private static void CheckAssets(string path, HashSet<string> expected, PackageSet packages)
    {
        using var assets = JsonDocument.Parse(File.ReadAllBytes(path));
        foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject())
        {
            if (library.Value.GetProperty("type").GetString() != "package")
                throw new InvalidDataException($"{library.Name} was not installed as a package.");
            if (library.Name.StartsWith("EditorKit.", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Legacy package in a Shin EditorKit consumer: {library.Name}.");
            if (!library.Name.StartsWith("Shin.EditorKit.", StringComparison.OrdinalIgnoreCase)) continue;
            var id = library.Name.Split('/')[0];
            if (!expected.Remove(id) || library.Name != $"{id}/{packages.Version}")
                throw new InvalidDataException($"Unexpected EditorKit dependency: {library.Name}.");
            using var archive = File.OpenRead(packages.Archive(id));
            if (library.Value.GetProperty("sha512").GetString() != Convert.ToBase64String(SHA512.HashData(archive)))
                throw new InvalidDataException($"Installed {id} is not the candidate build.");
        }
        if (expected.Count != 0) throw new InvalidDataException($"Not installed: {string.Join(", ", expected)}.");
    }
}
