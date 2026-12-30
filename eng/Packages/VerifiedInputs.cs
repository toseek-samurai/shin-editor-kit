using System.Security.Cryptography;

namespace EditorKit.Packaging;

internal static class VerifiedInputs
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMinutes(4), MaxResponseContentBufferSize = 80 * 1024 * 1024 };

    public static async Task<string> FetchAsync(string address, byte[] expected, string? destination = null)
    {
        string file = destination ?? Path.Combine("artifacts/verified-inputs", Path.GetFileName(address));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (!File.Exists(file))
        {
            Console.WriteLine($"Fetching {address}");
            var data = await Client.GetByteArrayAsync(address);
            using var source = new MemoryStream(data);
            Check(source);
            await File.WriteAllBytesAsync(file, data);
        }
        using var input = File.OpenRead(file);
        Check(input);
        return file;

        void Check(Stream source)
        {
            var hash = expected.Length == 32 ? SHA256.HashData(source) : SHA512.HashData(source);
            if (!hash.SequenceEqual(expected)) throw new InvalidDataException($"Digest mismatch: {file}");
        }
    }
}
