using System.IO.Compression;
using System.Security.Cryptography;

// Run only in the read-only inspection job, after inspecting the full candidate.
// NuGet signs the library on ingestion, but preserves the symbol archive verbatim.
if (args is not [var candidate, var published, var version])
    throw new ArgumentException("Expected candidate directory, public directory and version.");

var stem = $"Shin.EditorKit.Core.{version}";
using var original = ZipFile.OpenRead(Path.Combine(candidate, stem + ".nupkg"));
using var gallery = ZipFile.OpenRead(Path.Combine(published, stem + ".nupkg"));
var entries = gallery.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
if (!entries.Remove(".signature.p7s", out var signature) || signature.Length == 0)
    throw new InvalidDataException("Missing NuGet repository signature.");

foreach (var expected in original.Entries)
{
    if (!entries.Remove(expected.FullName, out var actual) || actual.Length != expected.Length)
        throw new InvalidDataException($"Missing or resized Core entry: {expected.FullName}");
    using var left = expected.Open();
    using var right = actual.Open();
    RequireEqual(left, right, expected.FullName);
}
if (entries.Count != 0) throw new InvalidDataException("Unexpected public Core package contents.");

using var symbols = File.OpenRead(Path.Combine(candidate, stem + ".snupkg"));
using var publishedSymbols = File.OpenRead(Path.Combine(published, stem + ".snupkg"));
RequireEqual(symbols, publishedSymbols, "Core symbols");
Console.WriteLine($"Confirmed {stem} payload and symbol archive against the selected CI artifact.");

static void RequireEqual(Stream expected, Stream actual, string name)
{
    if (!SHA256.HashData(expected).SequenceEqual(SHA256.HashData(actual)))
        throw new InvalidDataException($"Published bytes differ from CI: {name}");
}
