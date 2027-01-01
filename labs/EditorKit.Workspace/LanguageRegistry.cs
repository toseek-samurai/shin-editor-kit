using EditorKit.Core;

namespace EditorKit.Workspace;

/// <summary>Per-host selection by explicit language ID first, then a registered file extension.
/// Registration never launches providers; a virtual document need not have a file path.</summary>
public sealed class LanguageRegistry
{
    private readonly Dictionary<string, Func<BindingContext, EditorLanguage>> providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> extensions = new(StringComparer.OrdinalIgnoreCase);

    public void Register(string id, Func<BindingContext, EditorLanguage> factory, params string[] suffixes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(factory);
        if (suffixes.Any(s => string.IsNullOrEmpty(s) || s[0] != '.' || s.Length == 1 || extensions.ContainsKey(s)) ||
            suffixes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != suffixes.Length)
            throw new ArgumentException("Expected distinct, unregistered extensions starting with a dot.", nameof(suffixes));
        providers.Add(id, factory);
        foreach (var ext in suffixes) extensions.Add(ext, id);
    }

    public Func<BindingContext, EditorLanguage> Resolve(Uri uri, string? id = null)
    {
        id ??= extensions.GetValueOrDefault(Path.GetExtension(uri.AbsolutePath));
        return id != null && providers.TryGetValue(id, out var factory) ? factory : throw new NotSupportedException("No registered language.");
    }
}
