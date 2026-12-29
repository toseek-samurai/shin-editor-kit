namespace EditorKit.Core;

public sealed partial class EditorSession
{
    private static char Mate(char ch) => ch switch
    {
        '(' => ')', '[' => ']', '{' => '}', ')' => '(', ']' => '[', '}' => '{', _ => '\0'
    };

    /// <summary>Handle one explicitly typed bracket for a single range. False leaves ordinary input to the caller.</summary>
    public bool TryTypeBracket(char typed, LanguageAnalysis? syntax = null)
    {
        char mate = Mate(typed);
        if (mate == 0 || Document.IsReadOnly || Selections.Length != 1 || HasSnippet) return false;
        var basis = Document.Snapshot;
        int start = basis.GetOffset(Start), end = basis.GetOffset(End);
        if (InLiteral(syntax, start) || 2L * (end - start) + 2 > EditorDocument.HistoryCharacters) return false;
        char next = CharacterAt(basis, end);
        if (typed is ')' or ']' or '}')
        {
            if (HasSelection || next != typed) return false;
            MoveTo(basis.GetPoint(start + 1));
            return true;
        }
        if (!HasSelection && next != 0 && !char.IsWhiteSpace(next) && next is not (')' or ']' or '}' or ',' or ';' or ':'))
            return false;
        var edit = new TextEdit(Start, End, typed + SelectedText + mate);
        Document.ApplyEdits(basis, [edit], change =>
        {
            var range = new EditorSelection(change.After.GetPoint(start + 1), change.After.GetPoint(end + 1));
            if (Primary.IsReversed) range = new(range.Caret, range.Anchor);
            return new(identity, selection, SelectionSet.Single(range));
        });
        return true;
    }

    /// <summary>Remove both sides of an empty bracket pair around a single insertion point.</summary>
    public bool TryDeleteBracketPair(LanguageAnalysis? syntax = null)
    {
        if (Document.IsReadOnly || HasSelection || Selections.Length != 1 || HasSnippet) return false;
        var text = Document.Snapshot;
        int at = text.GetOffset(Caret);
        char left = CharacterAt(text, at - 1);
        if (left is not ('(' or '[' or '{') || CharacterAt(text, at) != Mate(left) ||
            InLiteral(syntax, at)) return false;
        var first = text.GetPoint(at - 1);
        var last = text.GetPoint(at + 1);
        if (text.Clamp(last) != last) return false;
        Document.ApplyEdits(text, [new(first, last, "")],
            _ => new(identity, selection, SelectionSet.Single(new(first))));
        return true;
    }

    /// <summary>Find a balanced pair next to the caret, ignoring classified literals and comments.
    /// The scan is bounded to 8,192 UTF-16 units and 128 nesting levels.</summary>
    public (TextPoint Left, TextPoint Right)? MatchingBrackets(LanguageAnalysis? syntax = null)
    {
        if (Selections.Length != 1 || HasSelection) return null;
        var text = Document.Snapshot;
        int at = text.GetOffset(Caret);
        char first = CharacterAt(text, at);
        if (Mate(first) == 0) first = CharacterAt(text, --at);
        if (Mate(first) == 0 || InLiteral(syntax, at)) return null;
        bool forward = first is '(' or '[' or '{';
        int depth = 1;
        Span<char> stack = stackalloc char[128];
        stack[0] = Mate(first);
        Span<char> buffer = stackalloc char[256];
        int remaining = Math.Min(8192, forward ? text.Length - at - 1 : at);
        int cursor = forward ? at + 1 : at;
        while (remaining > 0)
        {
            int count = Math.Min(buffer.Length, remaining);
            int start = forward ? cursor : cursor - count;
            text.Root.CopyTo(start, buffer[..count]);
            for (int i = 0; i < count; i++)
            {
                int index = forward ? i : count - 1 - i;
                var ch = buffer[index];
                if (Mate(ch) == 0 || InLiteral(syntax, start + index)) continue;
                if ((ch is '(' or '[' or '{') == forward)
                {
                    if (depth == stack.Length) return null;
                    stack[depth++] = Mate(ch);
                }
                else if (stack[--depth] != ch) return null;
                else if (depth == 0)
                {
                    var other = text.GetPoint(start + index);
                    return forward ? (text.GetPoint(at), other) : (other, text.GetPoint(at));
                }
            }
            remaining -= count;
            cursor += forward ? count : -count;
        }
        return null;
    }

    private static char CharacterAt(TextSnapshot text, int at)
    {
        if ((uint)at >= text.Length) return '\0';
        Span<char> one = stackalloc char[1];
        text.Root.CopyTo(at, one);
        return one[0];
    }

    private static bool InLiteral(LanguageAnalysis? syntax, int at)
    {
        if (syntax is null) return false;
        int i = syntax.FirstTokenAt(at);
        return i < syntax.Tokens.Length && syntax.Tokens[i].Span.Contains(at) &&
            syntax.Tokens[i].Kind is TokenKind.String or TokenKind.Comment;
    }
}
