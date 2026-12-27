using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.Json;

public sealed partial class JsonLanguage
{
    /// <inheritdoc/>
    public bool IsTrigger(char typed) => typed is '"' or ':' or ' ' or '-' or '_' || char.IsLetterOrDigit(typed);

    /// <inheritdoc/>
    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Snapshot.Length > JsonTokens.MaxLength || (uint)request.Offset > request.Snapshot.Length)
            return new(ImmutableArray<CompletionItem>.Empty);
        var source = GetRevision(request.Snapshot, cancellationToken).Source;
        return new(source is null ? [] : Complete(source.Text, source.Items, request.Offset, cancellationToken));
    }

    private ImmutableArray<CompletionItem> Complete(string text, Lexeme[] tokens, int at, CancellationToken token)
    {
        // Only the path to the caret needs to be balanced. A missing value, quote
        // or closing brace at the caret is the normal case during editing.
        var path = new Stack<(int Open, SchemaNode? Schema)>();
        int index = 0;
        while (index < tokens.Length)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            var part = tokens[index];
            if (part.Start >= at || part.IsScalar && part.End >= at) break;
            if (part.Kind is '{' or '[')
            {
                if (path.Count >= 64) return [];
                path.Push((index, ValueSchema(index)));
            }
            else if (part.Kind is '}' or ']')
            {
                if (!path.TryPop(out var frame) || tokens[frame.Open].Kind != (part.Kind == '}' ? '{' : '['))
                    return [];
            }
            index++;
        }

        char previous = index == 0 ? '\0' : tokens[index - 1].Kind;
        if (previous is not ('\0' or '{' or '[' or ',' or ':')) return [];
        bool key = path.TryPeek(out var parent) && tokens[parent.Open].Kind == '{' && previous is '{' or ',';
        var schema = key ? parent.Schema : ValueSchema(index);
        var range = new TextSpan(at, 0);
        string prefix = "";
        int next = index;
        if (index < tokens.Length && tokens[index] is { IsScalar: true } current &&
            (current.Start < at || !key && current.Start == at))
        {
            int end = current.End;
            if (current.Kind == '"')
            {
                if (at > current.Start)
                {
                    var input = text[current.Start..at];
                    var decoded = Decode(input);
                    if (decoded is not null) return []; // after the closing quote
                    prefix = Decode(input + "\"") ?? "";
                }
                // A missing quote must not cause us to replace a following brace or comma.
                if (Decode(text.AsSpan(current.Start, end - current.Start)) is null) end = at;
            }
            else prefix = text[current.Start..at];
            range = new(current.Start, end - current.Start);
            next++;
        }
        char following = next == tokens.Length ? '\0' : tokens[next].Kind;
        var results = ImmutableArray.CreateBuilder<CompletionItem>();
        if (key && schema is not null)
        {
            var used = Siblings(text, tokens, parent.Open, range.Length > 0 ? index : -1, token);
            foreach (var (name, quoted, field) in schema.Fields)
            {
                token.ThrowIfCancellationRequested();
                if (used.Contains(name) || !Matches(name)) continue;
                if (following == ':')
                    results.Add(new(name, range, quoted, field.Type, field.Description));
                else
                {
                    var seed = field.Literals[0];
                    string head = quoted + ": ";
                    var stop = Stop(seed);
                    string suffix = following == '"' ? "," : "";
                    results.Add(new(name, range, head + seed + suffix, field.Type, field.Description,
                        new(head.Length + stop.Start, stop.Length)));
                }
            }
        }
        else if (!key && following is '\0' or ',' or '}' or ']')
        {
            foreach (string literal in schema?.Literals ?? SchemaNode.Untyped)
            {
                token.ThrowIfCancellationRequested();
                string label = literal.StartsWith('"') ? Decode(literal) ?? literal : literal;
                if (!Matches(label)) continue;
                results.Add(new(label.Length == 0 ? literal : label, range, literal, schema?.Type,
                    schema?.Description, literal is "{}" or "[]" or "\"\"" ? Stop(literal) : null));
            }
        }
        return results.ToImmutable();

        bool Matches(string name) => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        SchemaNode? ValueSchema(int i)
        {
            if (!path.TryPeek(out var frame)) return root;
            if (tokens[frame.Open].Kind == '[') return frame.Schema?.Items;
            if (i < 2 || tokens[i - 1].Kind != ':') return null;
            var keyToken = tokens[i - 2];
            var name = Decode(text.AsSpan(keyToken.Start, keyToken.Span.Length));
            return name is null ? null : frame.Schema?.Properties.GetValueOrDefault(name);
        }
    }

    private static HashSet<string> Siblings(string text, Lexeme[] tokens, int open, int current, CancellationToken token)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        int depth = 0;
        for (int i = open + 1; i < tokens.Length; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var part = tokens[i];
            if (part.Kind is '{' or '[') depth++;
            if (part.Kind is '}' or ']' && --depth < 0) break;
            if (depth == 0 && i != current && part.Kind == '"' && i + 1 < tokens.Length &&
                tokens[i + 1].Kind == ':' && Decode(text.AsSpan(part.Start, part.Span.Length)) is { } key)
                used.Add(key);
        }
        return used;
    }

    private static string? Decode(ReadOnlySpan<char> literal)
    {
        if (literal.Length < 2 || literal[0] != '"' || literal[^1] != '"') return null;
        try { return JsonSerializer.Deserialize<string>(literal); }
        catch (JsonException) { return null; }
        catch (ArgumentException error) when (error.InnerException is System.Text.EncoderFallbackException) { return null; }
    }

    private static TextSpan Stop(string seed) => seed[0] == '"' || seed is "{}" or "[]"
        ? new(1, seed.Length - 2)
        : new(0, seed.Length);
}
