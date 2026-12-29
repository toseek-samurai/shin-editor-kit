using System.Diagnostics;
using System.Reflection;
using EditorKit.Packaging;
using EditorKit.JavaScript;

if (args is ["verify-runtime-inputs"] && File.Exists("EditorKit.slnx"))
{
    var temp = Directory.CreateTempSubdirectory("EditorKit-inputs-");
    try
    {
        await TypeScriptAssets.PrepareAsync(temp.FullName);
        foreach (var directory in RuntimePayload.Platforms.Append("common"))
        {
            var path = Path.Combine(temp.FullName, directory);
            string hash = RuntimePayload.Fingerprint(path);
            Console.WriteLine($"{directory}: {hash}");
            RuntimePayload.Check(directory, hash);
        }
        return 0;
    }
    finally { temp.Delete(true); }
}

var includeRuntime = args.LastOrDefault() == "--with-typescript";
if (includeRuntime) args = args[..^1];
if (args.Length is < 1 or > 2 || args[0] is not ("pack" or "inspect" or "verify") ||
    !File.Exists("EditorKit.slnx"))
{
    Console.Error.WriteLine("From the checkout root: dotnet run --project eng/Packages -- pack|inspect|verify [directory] [--with-typescript]");
    return 2;
}

var feed = Path.GetFullPath(args.ElementAtOrDefault(1) ?? "artifacts/candidate");
var identity = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
    .InformationalVersion.Split('+', 2);
var revision = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? identity.ElementAtOrDefault(1);
var packages = new PackageSet(feed, identity[0], revision, includeRuntime);

try
{
    if (args[0] == "pack")
    {
        if (Directory.Exists(feed) && Directory.EnumerateFileSystemEntries(feed).Any())
            throw new InvalidOperationException("Choose an empty output directory; candidates are never merged.");

        // Both solutions contain Core, Json and Avalonia. Only pack WPF from the Windows solution.
        var build = Directory.CreateTempSubdirectory("EditorKit-pack-");
        try
        {
            if (includeRuntime)
            {
                string stage = Path.Combine(build.FullName, "runtime");
                await TypeScriptAssets.StageAsync(stage);
                Dotnet.Run("pack", "eng/TypeScriptRuntime", "-c", "Release", "--disable-build-servers",
                    "--artifacts-path", build.FullName, "-p:ContinuousIntegrationBuild=true",
                    $"-p:RuntimeStage={stage}", $"-p:PackageOutputPath={feed}", "-nr:false");
            }
            foreach (var project in new[] { "EditorKit.slnx", "src/EditorKit.Wpf/EditorKit.Wpf.csproj" })
                Dotnet.Run("pack", project, "-c", "Release", "--disable-build-servers", "--artifacts-path", build.FullName,
                    "-p:ContinuousIntegrationBuild=true", $"-p:PathMap={build.FullName}=/_/build",
                    $"-p:PackageOutputPath={feed}", "-nr:false");
        }
        finally { build.Delete(recursive: true); }
    }

    packages.Inspect(writeChecksums: args[0] == "pack");
    if (args[0] == "verify") Consumers.Check(packages);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

internal static class Dotnet
{
    public static void Run(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        // Otherwise the collector can hold the consumer's temporary NuGet cache open on Windows.
        start.Environment["AVALONIA_TELEMETRY_OPTOUT"] = "1";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"dotnet {arguments[0]} failed (exit {process.ExitCode}).");
    }
}
