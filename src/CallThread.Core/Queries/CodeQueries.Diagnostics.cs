using Microsoft.CodeAnalysis;
using CallThread.Core.Formatting;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Compiler errors and warnings (no analyzers), grouped by file.
    /// </summary>
    /// <param name="project">Only this project (display name).</param>
    /// <param name="file">Only this file (absolute, solution-relative or path suffix).</param>
    /// <param name="severity">"error", "warning" (errors and warnings, the default) or "all" (adds info).</param>
    /// <param name="limit">Maximum diagnostics listed.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string> DiagnosticsAsync(
        string? project = null, string? file = null, string severity = "warning", int limit = 50, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var minimum = severity.Trim().ToLowerInvariant() switch
        {
            "error" or "errors" => DiagnosticSeverity.Error,
            "warning" or "warnings" or "" => DiagnosticSeverity.Warning,
            "all" or "info" => DiagnosticSeverity.Info,
            _ => (DiagnosticSeverity?)null,
        };
        if (minimum is null)
            return $"Unknown severity '{severity}'. Use error, warning or all.";

        limit = Math.Clamp(limit, 1, 500);
        var scope = "the solution";
        var diagnostics = new List<(Project Project, Diagnostic Diagnostic)>();

        if (!string.IsNullOrWhiteSpace(file))
        {
            var (document, problem) = FindDocument(view, file);
            if (document is null) return problem!;
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (model is not null)
                diagnostics.AddRange(model.GetDiagnostics(cancellationToken: ct).Select(d => (document.Project, d)));
            scope = view.RelativePath(document.FilePath);
        }
        else
        {
            IEnumerable<Project> projects = view.PrimaryProjects;
            if (!string.IsNullOrWhiteSpace(project))
            {
                var match = view.FindProject(project);
                if (match is null)
                {
                    return $"No project named '{project}'. Projects: "
                        + string.Join(", ", view.PrimaryProjects.Select(SolutionView.DisplayName));
                }

                projects = [match];
                scope = SolutionView.DisplayName(match);
            }

            foreach (var p in projects)
            {
                var compilation = await p.GetCompilationAsync(ct).ConfigureAwait(false);
                if (compilation is not null)
                    diagnostics.AddRange(compilation.GetDiagnostics(ct).Select(d => (p, d)));
            }

            if (scope == "the solution")
                scope = $"{Output.Plural(view.PrimaryProjects.Count, "project")}";
        }

        var kept = diagnostics
            .Where(x => x.Diagnostic.Severity >= minimum && !x.Diagnostic.IsSuppressed)
            .Select(x => (x.Project, x.Diagnostic, Path: x.Diagnostic.Location.IsInSource ? view.RelativePath(x.Diagnostic.Location.SourceTree!.FilePath) : null,
                Line: x.Diagnostic.Location.IsInSource ? x.Diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1 : 0))
            .DistinctBy(x => (x.Path, x.Line, x.Diagnostic.Id, x.Diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))
            .OrderBy(x => x.Path ?? "", StringComparer.Ordinal)
            .ThenBy(x => x.Line)
            .ThenByDescending(x => x.Diagnostic.Severity)
            .ThenBy(x => x.Diagnostic.Id, StringComparer.Ordinal)
            .ToList();

        var errors = kept.Count(x => x.Diagnostic.Severity == DiagnosticSeverity.Error);
        var warnings = kept.Count(x => x.Diagnostic.Severity == DiagnosticSeverity.Warning);
        var infos = kept.Count - errors - warnings;

        var o = new Output(Budget);
        var counts = minimum switch
        {
            DiagnosticSeverity.Error => Output.Plural(errors, "error"),
            DiagnosticSeverity.Warning => $"{Output.Plural(errors, "error")}, {Output.Plural(warnings, "warning")}",
            _ => $"{Output.Plural(errors, "error")}, {Output.Plural(warnings, "warning")}, {infos} info",
        };

        if (kept.Count == 0)
        {
            o.Line($"No {(minimum == DiagnosticSeverity.Error ? "errors" : "errors or warnings")} in {scope}.");
            return o.Render();
        }

        o.Line($"{counts} in {scope}");
        foreach (var group in kept.Take(limit).GroupBy(x => x.Path ?? $"(project {SolutionView.DisplayName(x.Project)})"))
        {
            o.Line(group.Key);
            foreach (var (_, d, _, line) in group)
            {
                var label = d.Severity switch
                {
                    DiagnosticSeverity.Error => "error",
                    DiagnosticSeverity.Warning => "warning",
                    _ => "info",
                };
                var message = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).ReplaceLineEndings(" ");
                o.Line($"  {(line > 0 ? line.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-"),-4} {label} {d.Id}: {message}");
            }
        }

        if (kept.Count > limit)
            o.Line($"… {kept.Count - limit} more not listed (limit={limit}). Narrow with project= or file=, or severity=error.");

        return o.Render("Narrow with project= or file=, or severity=error.");
    });
}
