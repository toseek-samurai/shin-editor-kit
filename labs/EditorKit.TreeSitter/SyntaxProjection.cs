using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.Workspace;
using TreeSitter;

namespace EditorKit.TreeSitter;

internal sealed record SyntaxReport(TextSnapshot Text, TextDelta? Edit, LanguageAnalysis Analysis,
    ImmutableArray<DocumentSymbol> Symbols, Dictionary<int, SyntaxRun> Runs, int Reused, string? MissingToken);

internal sealed class SyntaxProjection
{
    // Symbol numbers belong to one grammar. Do not share this table across languages.
    private readonly Dictionary<ushort, string> types = [];

    public SyntaxReport Project(Tree tree, TextSnapshot text, TextDelta? edit, SyntaxReport? previous,
        IReadOnlyList<global::TreeSitter.Range>? changes, CancellationToken token)
    {
        var tokens = ImmutableArray.CreateBuilder<SyntaxToken>(previous?.Analysis.Tokens.Length ?? 64);
        var folds = ImmutableArray.CreateBuilder<FoldRange>(previous?.Analysis.Folds.Length ?? 8);
        var symbols = ImmutableArray.CreateBuilder<DocumentSymbol>(previous?.Symbols.Length ?? 8);
        var runs = new SyntaxRuns(previous, edit, changes, tokens, folds, symbols);
        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        var names = new Dictionary<int, TokenKind>();
        int visited = 0, recoveryEnd = -1;
        string? missing = null;
        using var cursor = tree.Walk();
        while (true)
        {
            if ((visited++ & 127) == 0) token.ThrowIfCancellationRequested();
            var node = cursor.CurrentNode;
            ushort id = node.TypeId;
            if (!types.TryGetValue(id, out var type)) types[id] = type = node.Type;
            int start = node.StartIndex, end = node.EndIndex;
            if (cursor.CurrentDepth == 1 && runs.Begin(node, start, end, text))
            {
                if (!Next(cursor)) break;
                continue;
            }
            var span = new TextSpan(start, end - start);
            if ((node.IsMissing || node.IsError) && start >= recoveryEnd && diagnostics.Count < 100)
            {
                // An ERROR node may cover the entire rest of a file and contain
                // many secondary errors. Mark its first line, not all descendants.
                recoveryEnd = Math.Max(start + 1, end);
                if (node.IsMissing) missing = type;
                var point = text.GetPoint(start);
                int width = Math.Min(span.Length, Math.Min(80, text.GetLineLength(point.Line) - point.Column));
                diagnostics.Add(node.IsMissing
                    ? new(span, $"Expected {type}.") { Code = "syntax.missing" }
                    : new(new(start, width), "Unexpected syntax.") { Code = "syntax.unexpected" });
            }

            string? category = Declaration(type);
            if (category != null && node.GetChildForField("name") is { } name &&
                name.EndIndex - name.StartIndex is > 0 and <= 160)
            {
                var selection = new TextSpan(name.StartIndex, name.EndIndex - name.StartIndex);
                if (symbols.Count < SyntaxRuns.MaxSymbols) symbols.Add(new(name.Text, category, selection, span));
                names[selection.Start] = category is "function" or "method" or "constructor"
                    ? TokenKind.Function : category == "property" ? TokenKind.Property : TokenKind.Type;
            }
            if ((category != null || IsBlock(type)) && folds.Count < SyntaxRuns.MaxFolds)
            {
                int first = text.GetPoint(start).Line, last = text.GetPoint(end).Line;
                if (last - first >= 2 && (folds.Count == 0 || folds[^1].FirstLine < first))
                    folds.Add(new(first, last));
            }

            // Use a cursor instead of recursive traversal or allocating child collections.
            var literal = Literal(type);
            if ((!literal.HasValue || node.HasError) && cursor.GotoFirstChild()) continue;
            if (span.Length > 0 && !node.IsError)
            {
                TokenKind? kind = names.Remove(start, out var role) ? role :
                    literal ?? Leaf(node, type, type is "identifier" or "field_identifier" ? cursor.CurrentFieldName : null);
                if (kind != null) tokens.Add(new(span, kind.Value));
            }
            if (!Next(cursor)) break;
        }

        var index = runs.Finish();
        return new(text, edit, new()
        {
            Tokens = tokens.DrainToImmutable(), Folds = folds.DrainToImmutable(), Diagnostics = diagnostics.ToImmutable()
        }, symbols.DrainToImmutable(), index, runs.Reused, missing);
    }

    private static bool Next(TreeCursor cursor)
    {
        while (!cursor.GotoNextSibling())
            if (!cursor.GotoParent()) return false;
        return true;
    }

    private static string? Declaration(string type) => type switch
    {
        "class" or "class_definition" or "class_declaration" => "class",
        "method" or "method_declaration" or "singleton_method" => "method",
        "function_definition" or "function_declaration" or "function_item" or "local_function_statement" => "function",
        "struct_item" or "struct_declaration" => "struct",
        "record_declaration" => "record",
        "enum_item" or "enum_declaration" => "enum",
        "interface_declaration" or "trait_item" => "interface",
        "constructor_declaration" => "constructor",
        "type_spec" or "type_item" => "type",
        "property_declaration" => "property",
        "module" or "mod_item" => "module",
        "namespace_declaration" => "namespace",
        _ => null
    };

    private static bool IsBlock(string type) => type is "block" or "body_statement" or "declaration_list" or
        "class_body" or "field_declaration_list" or "impl_item" or "block_comment" or "match_block" or
        "array" or "list" or "dictionary" or "object_creation_expression" or "struct_type";

    private static TokenKind? Literal(string type) => type switch
    {
        "comment" or "line_comment" or "block_comment" => TokenKind.Comment,
        "string" or "string_literal" or "character_literal" or "char_literal" or "raw_string_literal" or
            "interpreted_string_literal" or "verbatim_string_literal" or "rune_literal" or "string_content" => TokenKind.String,
        "integer" or "float" or "integer_literal" or "int_literal" or "float_literal" or "real_literal" or
            "decimal_integer_literal" or "decimal_floating_point_literal" or "hex_integer_literal" => TokenKind.Number,
        _ => null
    };

    private static TokenKind? Leaf(Node node, string type, string? field) => type switch
    {
        "type_identifier" or "primitive_type" or "predefined_type" or "constant" => TokenKind.Type,
        "identifier" or "field_identifier" when field is "function" or "method" => TokenKind.Function,
        "field_identifier" or "property_identifier" => TokenKind.Property,
        "identifier" when field == "type" => TokenKind.Type,
        "identifier" => TokenKind.Variable,
        "true" or "false" or "none" or "null_literal" or "boolean_literal" or "this" or "self" or "nil" => TokenKind.Keyword,
        _ when !node.IsNamed && type.Length > 0 && char.IsAsciiLetter(type[0]) => TokenKind.Keyword,
        _ => null
    };
}
