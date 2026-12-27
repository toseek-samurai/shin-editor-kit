using System.Runtime.CompilerServices;

namespace EditorKit.Core;

/// <summary>Shares one parsed revision between services of one language instance. The cache does not
/// keep a closed document alive, even if the parse result contains a reference to its snapshot.</summary>
public sealed class LanguageRevisionCache<T>(Func<TextSnapshot, CancellationToken, T> parse) where T : class
{
    private readonly ConditionalWeakTable<TextSnapshot, T> latest = new();

    /// <summary>Parse on the caller's worker if the snapshot identity changed. Only successful results
    /// are cached. Keep slow optional analysis outside the parser so it cannot block completion.</summary>
    public T Get(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        lock (latest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (latest.TryGetValue(snapshot, out var cached)) return cached;
            var result = parse(snapshot, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (latest.FirstOrDefault().Key is { } previous) latest.Remove(previous);
            latest.Add(snapshot, result);
            return result;
        }
    }
}
