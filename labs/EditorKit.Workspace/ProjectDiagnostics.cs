using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using EditorKit.Core;

namespace EditorKit.Workspace;

/// <summary>The host supplies only reports for the current authorized working copy.</summary>
public sealed record ProjectFile(string Key, string Name, TextSnapshot Text, EditorLanguage? Language,
    IEnumerable<ProjectIssue>? Issues = null);
public sealed record ProjectIssue(string Message, DiagnosticSeverity Severity, TextSpan? Range, string? Code = null);

/// <summary>Retain small diagnostic reports, not documents, analyses, code actions or their snapshots.</summary>
public sealed class ProjectDiagnostics
{
    private sealed record Report(WeakReference<EditorLanguage> Language, ImmutableArray<ProjectIssue> Issues);
    private readonly ConditionalWeakTable<TextSnapshot, Report> reports = new();

    public void Remember(TextSnapshot text, EditorLanguage language, LanguageAnalysis analysis)
    {
        if (!analysis.HasDiagnosticReport) return;
        reports.AddOrUpdate(text, new(new(language),
            [.. analysis.Diagnostics.Concat(analysis.Notices).Take(512).Select(FromDiagnostic)]));
    }

    private static ProjectIssue FromDiagnostic(Diagnostic d) => new(d.Message, d.Severity, d.Span, d.Code);

    public ProjectHit[] Collect(IEnumerable<ProjectFile> files)
    {
        var hits = new List<ProjectHit>();
        foreach (var file in files)
        {
            IEnumerable<ProjectIssue> items = file.Issues ?? [];
            if (file.Language?.AdditionalDiagnostics is { } extra && extra.Snapshot == file.Text)
                items = items.Concat(extra.Items.Select(FromDiagnostic));
            if (reports.TryGetValue(file.Text, out var report) &&
                report.Language.TryGetTarget(out var current) && ReferenceEquals(current, file.Language))
                items = items.Concat(report.Issues);
            var seen = new HashSet<(int?, string, DiagnosticSeverity)>();
            foreach (var issue in items)
            {
                if (issue.Range is { } span && !span.Fits(file.Text.Length)) continue;
                string message = issue.Message.StartsWith("BFF: ", StringComparison.Ordinal) ? issue.Message[5..] : issue.Message;
                if (!seen.Add((issue.Range?.Start, message, issue.Severity))) continue;
                string title = issue.Code == null ? file.Name : $"{file.Name}  /  {issue.Code}";
                hits.Add(new(file.Key, title, issue.Message, file.Text, issue.Range)
                    { Severity = issue.Severity, ShortName = file.Name[(file.Name.LastIndexOf('/') + 1)..].TrimStart() });
                if (hits.Count == 2048) break;
            }
            if (hits.Count == 2048) break;
        }
        return [.. hits.OrderBy(hit => hit.Severity).ThenBy(hit => hit.Name, StringComparer.Ordinal)
            .ThenBy(hit => hit.Span?.Start)];
    }
}
