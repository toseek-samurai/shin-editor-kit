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
        var folders = RuntimePayload.Platforms.Append("common").ToDictionary(name => name,
            name => RuntimePayload.Fingerprint(Path.Combine(temp.FullName, name)));
        foreach (var (directory, hash) in folders) Console.WriteLine($"{directory}: {hash}");
        foreach (var (directory, hash) in folders) RuntimePayload.Check(directory, hash);
        return 0;
    }
    finally { temp.Delete(true); }
}

if (args is ["stage-runtime", var destination] && File.Exists("EditorKit.slnx"))
{
    if (Directory.Exists(destination)) throw new InvalidOperationException("Use a new runtime stage directory.");
    await TypeScriptAssets.StageAsync(Path.GetFullPath(destination));
    return 0;
}

var includeRuntime = args.LastOrDefault() == "--with-typescript";
if (includeRuntime) args = args[..^1];
int? soakSeconds = null;
if (includeRuntime && args is ["verify", .., "--soak-seconds", var duration] &&
    int.TryParse(duration, out int seconds) && seconds is >= 1 and <= 7200)
{
    soakSeconds = seconds;
    args = args[..^2];
}
string? baseline = null;
if (args is ["pack", .., "--baseline", var baselinePath] && !baselinePath.StartsWith("--", StringComparison.Ordinal))
{
    baseline = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baselinePath));
    args = args[..^2];
}
if (args.Length is < 1 or > 2 || args[0] is not ("pack" or "inspect" or "verify") ||
    args.ElementAtOrDefault(1)?.StartsWith("--", StringComparison.Ordinal) == true ||
    !File.Exists("EditorKit.slnx"))
{
    Console.Error.WriteLine("From the checkout root: dotnet run --project eng/Packages -- pack|inspect|verify [directory] [--baseline directory (pack only)] [--soak-seconds 1-7200 (verify with runtime only)] [--with-typescript]");
    return 2;
}

var feed = Path.GetFullPath(args.ElementAtOrDefault(1) ?? "artifacts/candidate");
var identity = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
    .InformationalVersion.Split('+', 2);

try
{
    var revision = Git("rev-parse HEAD");
    if (revision.Length is not (40 or 64) || !revision.All(char.IsAsciiHexDigit) ||
        identity.ElementAtOrDefault(1) != revision ||
        Environment.GetEnvironmentVariable("GITHUB_SHA") is { } expected && expected != revision)
        throw new InvalidOperationException("The packager, checkout and CI revision must agree. Rebuild eng/Packages for HEAD.");
    var packages = new PackageSet(feed, identity[0], revision, includeRuntime);
    if (args[0] == "pack")
    {
        RequireCleanCheckout(revision);
        if (Directory.Exists(feed) && Directory.EnumerateFileSystemEntries(feed).Any())
            throw new InvalidOperationException("Choose an empty output directory; candidates are never merged.");

        string[] comparison = baseline is null ? [] : await ApiBaseline.PrepareAsync(baseline, PackageSet.Libraries);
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
                Dotnet.Run(["pack", project, "-c", "Release", "--disable-build-servers", "--artifacts-path", build.FullName,
                    "-p:ContinuousIntegrationBuild=true", $"-p:PathMap={build.FullName}=/_/build",
                    $"-p:PackageOutputPath={feed}", "-nr:false", .. comparison]);
        }
        finally { build.Delete(recursive: true); }
        RequireCleanCheckout(revision);
    }

    packages.Inspect(writeChecksums: args[0] == "pack");
    if (args[0] == "verify") Consumers.Check(packages, soakSeconds);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void RequireCleanCheckout(string revision)
{
    if (Git("status --porcelain --untracked-files=normal").Length != 0 || Git("rev-parse HEAD") != revision)
        throw new InvalidOperationException("Candidate packing requires a clean, unchanged checkout. Use dotnet pack for development builds.");
}

static string Git(string arguments)
{
    using var process = Process.Start(new ProcessStartInfo("git", arguments)
        { UseShellExecute = false, RedirectStandardOutput = true })!;
    var result = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"git {arguments} failed.");
    return result.Trim();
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
