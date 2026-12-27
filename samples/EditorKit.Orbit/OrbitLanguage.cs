using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using EditorKit.Core;

namespace EditorKit.Orbit;

/// <summary>Sample host language. The vocabulary belongs to a workspace, not to a process.</summary>
public sealed partial class OrbitLanguage : ILanguageAnalyzer, ICompletionProvider
{
    private const int MaxLines = 4096;
    private static readonly string[] Modes = ["direct", "transfer", "survey"];
    private static readonly Dictionary<string, string> Fields = new(StringComparer.Ordinal)
    {
        ["from"] = "Departure station",
        ["to"] = "Destination station",
        ["mode"] = "Flight profile: direct, transfer or survey",
        ["speed"] = "Cruise speed in km/s"
    };
    private readonly string[] stations;

    private OrbitLanguage(IEnumerable<string> catalog)
    {
        stations = catalog.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (stations.Length == 0 || stations.Any(s => !Identifier().IsMatch(s)))
            throw new ArgumentException("Provide station identifiers, e.g. Luna or Deep-Space-1.", nameof(catalog));
    }

    public static EditorLanguage Create(params string[] stations)
    {
        var orbit = new OrbitLanguage(stations);
        return new(orbit, orbit);
    }

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_-]*\z")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\S+")]
    private static partial Regex Word();

    private static bool TooLarge(TextSnapshot text) =>
        text.LineCount > MaxLines || text.LongestLine > 4096 || text.Length > 262144;

    public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TooLarge(snapshot))
            return new(new LanguageAnalysis { Diagnostics = [new(default, "Orbit sample limit exceeded.", DiagnosticSeverity.Information)] });

        var tokens = ImmutableArray.CreateBuilder<SyntaxToken>();
        var issues = ImmutableArray.CreateBuilder<Diagnostic>();
        var folds = ImmutableArray.CreateBuilder<FoldRange>();
        int open = -1;
        for (int line = 0; line < snapshot.LineCount; line++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = snapshot.GetLine(line);
            var words = Word().Matches(text);
            if (words.Count == 0) continue;
            int origin = snapshot.GetOffset(new(line, 0));
            var key = words[0].Value;
            var keySpan = new TextSpan(origin + words[0].Index, key.Length);
            if (key.StartsWith('#'))
            {
                tokens.Add(new(new(keySpan.Start, text.Length - words[0].Index), TokenKind.Comment));
                continue;
            }

            if (key == "}" && open >= 0 && words.Count == 1)
            {
                if (line > open + 1) folds.Add(new(open, line));
                open = -1;
                continue;
            }
            if (open < 0)
            {
                if (key != "route" || words.Count != 3 || words[2].Value != "{" || !Identifier().IsMatch(words[1].Value))
                {
                    Report(keySpan, "orbit.route", "Expected route <name> {");
                    continue;
                }
                open = line;
                tokens.Add(new(keySpan, TokenKind.Keyword, "Named flight route"));
                tokens.Add(new(new(origin + words[1].Index, words[1].Length), TokenKind.Function));
                continue;
            }
            if (!Fields.TryGetValue(key, out var help))
            {
                Report(keySpan, "orbit.field", "Expected from, to, mode or speed.");
                continue;
            }
            tokens.Add(new(keySpan, TokenKind.Property, help));
            if (words.Count != 2)
            {
                Report(keySpan, "orbit.argument", "Expected one value.");
                continue;
            }

            var argument = words[1];
            var span = new TextSpan(origin + argument.Index, argument.Length);
            var value = argument.Value;
            if (key == "speed")
            {
                tokens.Add(new(span, TokenKind.Number, help));
                if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) || n <= 0)
                    Report(span, "orbit.speed", "Expected a positive speed.");
                continue;
            }
            string kind = key == "mode" ? "flight profile" : "station";
            tokens.Add(new(span, TokenKind.Type, help));
            var canonical = Choices(key).FirstOrDefault(s => s.Equals(value, StringComparison.OrdinalIgnoreCase));
            if (canonical == value) continue;
            QuickFix? fix = canonical is null ? null : new($"Use {canonical}", snapshot,
                new TextEdit(new(line, argument.Index), new(line, argument.Index + argument.Length), canonical));
            Report(span, "orbit.value", $"Unknown {kind}. Names are case-sensitive.", fix);
        }
        if (open >= 0)
            Report(new(snapshot.Length, 0), "orbit.close", "Unclosed route.",
                new QuickFix("Close route", snapshot, new TextEdit(snapshot.End, snapshot.End,
                    (snapshot.End.Column == 0 ? "" : NewLine(snapshot)) + "}")));
        return new(new LanguageAnalysis { Tokens = tokens.ToImmutable(), Folds = folds.ToImmutable(), Diagnostics = issues.ToImmutable() });

        void Report(TextSpan span, string code, string message, QuickFix? fix = null)
        {
            if (issues.Count < 100) issues.Add(new(span, message) { Code = code, Fix = fix });
        }
    }

    public bool IsTrigger(char typed) => char.IsAsciiLetterOrDigit(typed) || typed is ' ' or '-' or '_';

    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = request.Snapshot;
        if (TooLarge(source)) return new(ImmutableArray<CompletionItem>.Empty);
        var (line, column) = source.GetPoint(request.Offset);
        var text = source.GetLine(line);
        var words = Word().Matches(text);
        if (words.Count > 2 || text.AsSpan().TrimStart().StartsWith("#"))
            return new(ImmutableArray<CompletionItem>.Empty);
        bool inRoute = false;
        for (int i = line - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previous = source.GetLine(i).AsSpan().Trim();
            if (previous.StartsWith('#')) continue;
            if (previous.SequenceEqual("}")) break;
            if (previous.EndsWith('{')) { inRoute = true; break; }
        }

        bool argument = words.Count > 0 && column > words[0].Index + words[0].Length;
        var word = argument ? words.Count == 2 ? words[1] : null : words.Count > 0 ? words[0] : null;
        int start = word?.Index ?? column;
        if (column < start || column > start + (word?.Length ?? 0)) return new(ImmutableArray<CompletionItem>.Empty);
        var span = new TextSpan(request.Offset - column + start, word?.Length ?? 0);
        var prefix = text[start..column];
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        if (!inRoute && !argument && words.Count <= 1 && Matches("route"))
        {
            var nl = NewLine(source);
            items.Add(new("route", span, $"route Trip {{{nl}  from {stations[0]}{nl}  to {stations[^1]}{nl}}}",
                "snippet", "Start a flight route", new(6, 4)));
        }
        else if (inRoute && !argument)
        {
            foreach (var (field, help) in Fields)
                if (Matches(field)) items.Add(new(field, span, field, "field", help));
        }
        else if (inRoute && argument)
        {
            string field = words[0].Value;
            foreach (var choice in Choices(field))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Matches(choice)) items.Add(new(choice, span, choice, field == "mode" ? "mode" : "station", Fields[field]));
            }
        }
        return new(items.ToImmutable());

        bool Matches(string name) => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private string[] Choices(string field) => field switch
    {
        "from" or "to" => stations,
        "mode" => Modes,
        _ => []
    };

    private static string NewLine(TextSnapshot text) =>
        text.LineCount == 1 ? "\n" : text.GetText(new(0, text.GetLineLength(0)), new(1, 0));
}
