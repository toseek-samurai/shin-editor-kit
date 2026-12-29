using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.Json;

/// <summary>Strict JSON with an optional host-supplied local schema. No registry or network access.</summary>
public sealed partial class JsonLanguage : ILanguageAnalyzer, ICompletionProvider, IEditorFormatter
{
    private readonly SchemaNode? root;
    private readonly ConditionalWeakTable<TextSnapshot, Revision> latest = new();

    private JsonLanguage(string? schema)
    {
        if (schema is not null) root = SchemaNode.Parse(JsonElement.Parse(schema));
    }

    /// <summary>Create a local JSON adapter. Share one instance across views of a document.
    /// Unknown schema keywords are rejected at setup; no references are fetched.</summary>
    public static EditorLanguage Create(string? schema = null)
    {
        var services = new JsonLanguage(schema);
        return new(services, services) { Formatter = services };
    }

    /// <inheritdoc/>
    public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.Length > JsonTokens.MaxLength) return new(LimitReached);
        var revision = GetRevision(snapshot, cancellationToken);
        return new(revision.Analyze(snapshot, root, cancellationToken));
    }

    // Undo owns older snapshots. Weak keys alone would retain an analysis for
    // every revision in the undo stack. Keep only the last requested revision.
    private Revision GetRevision(TextSnapshot snapshot, CancellationToken cancellation)
    {
        Revision revision;
        lock (latest)
        {
            if (latest.TryGetValue(snapshot, out var found)) return found;
            cancellation.ThrowIfCancellationRequested();
            var previous = latest.FirstOrDefault();
            var source = snapshot.Length >= 4096 ? previous.Value?.Source : null;
            revision = new(JsonTokens.Scan(snapshot.GetText(), source, cancellation));
            if (previous.Key is not null) latest.Remove(previous.Key);
            latest.Add(snapshot, revision);
        }
        return revision;
    }

    private sealed class Revision(JsonTokens? source)
    {
        public JsonTokens? Source { get; } = source;
        private LanguageAnalysis? analysis;

        public LanguageAnalysis Analyze(TextSnapshot snapshot, SchemaNode? schema, CancellationToken cancellation)
        {
            if (Source is null) return LimitReached;
            // Completion only needs the tokens; it never waits for validation.
            lock (Source)
            {
                cancellation.ThrowIfCancellationRequested();
                return analysis ??= new Analysis(snapshot, Source.Text, Source.Items, Source.ScalarCount, cancellation).Run(schema);
            }
        }
    }

    private static readonly LanguageAnalysis LimitReached = new()
    {
        Diagnostics = [new(default, "JSON analysis paused: document or token limit exceeded.", DiagnosticSeverity.Information)]
    };

    private sealed class Analysis(TextSnapshot snapshot, string text, Lexeme[] tokens, int scalarCount,
        CancellationToken cancellation)
    {
        private const int MaxDiagnostics = 100;
        private readonly List<Diagnostic> diagnostics = [];
        private readonly List<FoldRange> folds = [];
        private readonly ImmutableArray<SyntaxToken>.Builder colors = ImmutableArray.CreateBuilder<SyntaxToken>(scalarCount);
        private readonly List<HashSet<string>> namesByDepth = [];
        private int cursor;

        public LanguageAnalysis Run(SchemaNode? schema)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                Visit(doc.RootElement, schema);
            }
            catch (JsonException error)
            {
                var at = ErrorOffset(error);
                var message = error.Message.Split(" LineNumber:", 2)[0];
                if (!ReportTrailingComma(at))
                    Report(new(at, at == text.Length ? 0 : 1), message, code: "json.syntax");
                ColorIncomplete();
            }
            catch (ArgumentException error) when (error.InnerException is EncoderFallbackException encoding)
            {
                Report(new(encoding.Index, 1), "Invalid UTF-16 character.");
                ColorIncomplete();
            }
            catch (InvalidOperationException) when (cursor < tokens.Length && tokens[cursor].Kind == '"')
            {
                // The reader accepts escaped, unpaired surrogates but cannot decode them as strings.
                Report(tokens[cursor].Span, "Invalid Unicode escape.");
                colors.Clear();
                ColorIncomplete();
            }
            return new()
            {
                Diagnostics = [.. diagnostics.OrderBy(d => d.Span.Start)],
                Tokens = colors.MoveToImmutable(),
                Folds = [.. folds.OrderBy(f => f.FirstLine)]
            };
        }

        private void Report(TextSpan span, string message, DiagnosticSeverity severity = DiagnosticSeverity.Error,
            string code = "json.syntax", QuickFix? fix = null)
        {
            if (diagnostics.Count < MaxDiagnostics)
                diagnostics.Add(new(span, message, severity) { Code = code, Fix = fix });
        }

        private bool ReportTrailingComma(int at)
        {
            if (at >= text.Length || text[at] is not ('}' or ']')) return false;
            int i = Array.FindIndex(tokens, t => t.Start == at);
            if (i < 2 || tokens[i - 1].Kind != ',' || tokens[i - 2].Kind is not ('v' or '"' or ']' or '}')) return false;
            var comma = tokens[i - 1].Span;
            Report(comma, "JSON does not allow a trailing comma.", code: "json.trailing-comma",
                fix: Replace(comma, "Remove trailing comma", ""));
            return true;
        }

        private QuickFix Replace(TextSpan span, string title, string replacement) =>
            new(title, snapshot, new TextEdit(snapshot.GetPoint(span.Start), snapshot.GetPoint(span.End), replacement));

        private int ErrorOffset(JsonException error)
        {
            // JsonException counts LF and UTF-8 bytes, the editor counts UTF-16 and also supports lone CR.
            int start = 0;
            for (long line = 0; line < error.LineNumber; line++)
            {
                int lf = text.IndexOf('\n', start);
                if (lf < 0) return text.Length;
                start = lf + 1;
            }
            long remaining = error.BytePositionInLine ?? 0;
            foreach (var rune in text.AsSpan(start).EnumerateRunes())
            {
                if (remaining < rune.Utf8SequenceLength) break;
                start += rune.Utf16SequenceLength;
                remaining -= rune.Utf8SequenceLength;
            }
            return start;
        }

        // Walk the framework's validated structure alongside the UTF-16 token stream.
        // This preserves precise key/value ranges, including escaped and duplicate keys.
        private void Visit(JsonElement value, SchemaNode? schema, int objectDepth = 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var first = tokens[cursor];
            if (schema?.Validate(value) is { } problem && diagnostics.Count < MaxDiagnostics)
            {
                var canonical = schema.CanonicalChoice(value);
                var fix = canonical is null ? null : Replace(first.Span, $"Use {canonical}", canonical);
                if (fix is null && first.IsScalar && schema.HasSmallChoiceSet)
                {
                    var actions = schema.Literals.Select(literal => Replace(first.Span, $"Use {literal}", literal)).ToImmutableArray();
                    diagnostics.Add(new(first.Span, problem)
                    {
                        Code = "json.value", Alternatives = actions
                    });
                }
                else Report(first.Span, problem, code: "json.value", fix: fix);
            }
            if (first.IsScalar)
            {
                if (first.Kind == '"' && text.AsSpan(first.Start, first.End - first.Start).Contains('\\'))
                    _ = value.GetString();
                AddColor(cursor++, schema?.Hint);
                return;
            }

            cursor++;
            if (first.Kind == '{')
            {
                if (namesByDepth.Count == objectDepth) namesByDepth.Add(new(StringComparer.Ordinal));
                var names = namesByDepth[objectDepth];
                names.Clear();
                foreach (var member in value.EnumerateObject())
                {
                    if (tokens[cursor].Kind == ',') cursor++;
                    string name = member.Name;
                    var child = schema?.Properties.GetValueOrDefault(name);
                    var key = tokens[cursor].Span;
                    if (!names.Add(name)) Report(key, "Duplicate property.", DiagnosticSeverity.Warning, "json.duplicate");
                    if (child is null && schema?.Closed == true) Report(key, "Unknown property.", code: "json.unknown");
                    AddColor(cursor, child?.Hint);
                    cursor += 2; // key and colon
                    Visit(member.Value, child, objectDepth + 1);
                }
                if (schema is not null)
                    foreach (var key in schema.Required)
                        if (!names.Contains(key)) Report(tokens[cursor].Span, $"Missing required property: {key}.", code: "json.required");
            }
            else
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (tokens[cursor].Kind == ',') cursor++;
                    Visit(item, schema?.Items, objectDepth);
                }
            }

            var closing = tokens[cursor++];
            if (!text.AsSpan(first.Start, closing.Start - first.Start).ContainsAny('\r', '\n')) return;
            int from = snapshot.GetPoint(first.Start).Line;
            int to = snapshot.GetPoint(closing.Start).Line;
            if (to > from + 1) folds.Add(new(from, to));
        }

        private void ColorIncomplete()
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                if ((i & 255) == 0) cancellation.ThrowIfCancellationRequested();
                if (tokens[i].IsScalar) AddColor(i, null);
            }
        }

        private void AddColor(int i, string? hint)
        {
            var token = tokens[i];
            var kind = token.Kind switch
            {
                '"' when i + 1 < tokens.Length && tokens[i + 1].Kind == ':' => TokenKind.Property,
                '"' => TokenKind.String,
                _ when text[token.Start] == '-' || char.IsAsciiDigit(text[token.Start]) => TokenKind.Number,
                _ => TokenKind.Keyword
            };
            colors.Add(new(token.Span, kind, string.IsNullOrEmpty(hint) ? null : hint));
        }
    }
}
