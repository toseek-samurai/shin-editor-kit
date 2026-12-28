using EditorKit.Core;

namespace EditorKit.Views;

internal static class SymbolNavigation
{
    public static bool TryNavigate(SymbolTargets? targets, TextSnapshot snapshot, int offset, bool nextReference,
        Action<TextPoint, TextPoint> select, Action<DocumentLocation>? externalRequest)
    {
        var target = targets?.Definition;
        var external = targets?.ExternalDefinition;
        if (nextReference)
        {
            target = null;
            external = targets is { ExternalReferences.IsDefaultOrEmpty: false }
                ? targets.ExternalReferences[0] : null;
            if (targets is { References.IsDefaultOrEmpty: false })
            {
                if (external is null || externalRequest is null) target = targets.References[0];
                foreach (var reference in targets.References)
                {
                    if (reference.Start <= offset || reference.Contains(offset)) continue;
                    target = reference;
                    break;
                }
            }
        }
        if (target is null && external is { Span.Length: > 0 } location &&
            location.Span.Fits(location.Snapshot.Length) && externalRequest is { } navigate)
        {
            navigate(location);
            return true;
        }
        if (target is { Length: > 0 } span && span.Fits(snapshot.Length))
        {
            var start = snapshot.GetPoint(span.Start);
            var end = snapshot.GetPoint(span.End);
            if (snapshot.GetOffset(start) == span.Start && snapshot.GetOffset(end) == span.End &&
                snapshot.Clamp(start) == start && snapshot.Clamp(end) == end)
            {
                select(start, end);
                return true;
            }
        }
        return false;
    }
}
