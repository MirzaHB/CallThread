using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Frameworks.Boundaries;
using CallThread.Core.Symbols;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Without a service: every DI registration grouped by file. With a service: what it resolves to and
    /// which constructors take it.
    /// </summary>
    public Task<string> DiRegistrationsAsync(string? service = null, string? project = null, int limit = 200, CancellationToken ct = default)
        => GuardWithIndex(async () =>
        {
            var view = await ViewAsync(ct).ConfigureAwait(false);
            var index = await DiIndex.GetAsync(view, ct).ConfigureAwait(false);

            Project? projectFilter = null;
            if (!string.IsNullOrWhiteSpace(project))
            {
                projectFilter = view.FindProject(project);
                if (projectFilter is null)
                    return $"No project named '{project}'. Projects: {string.Join(", ", view.PrimaryProjects.Select(SolutionView.DisplayName))}";
            }

            if (!string.IsNullOrWhiteSpace(service))
                return await DescribeServiceAsync(view, index, service, ct).ConfigureAwait(false);

            var rows = FrameworkRows.FromIndex(view, index)
                .Where(r => projectFilter is null || r.Project == SolutionView.DisplayName(projectFilter))
                .ToList();
            return FrameworkRows.RenderRegistrations(rows, projectFilter is null ? null : SolutionView.DisplayName(projectFilter), limit, Budget);
        }, reader => string.IsNullOrWhiteSpace(service) ? reader.DiRegistrationsAsync(project, limit, Budget, ct) : Task.FromResult<string?>(null));

    private async Task<string> DescribeServiceAsync(SolutionView view, DiIndex index, string service, CancellationToken ct)
    {
        var (symbol, problem) = await ResolveOneAsync(view, service, ct).ConfigureAwait(false);
        if (symbol is null) return problem!;
        if (symbol is not INamedTypeSymbol type)
            return $"{SymbolText.Kind(symbol)} {SymbolText.MemberName(symbol)} is not a type; DI services are types (interfaces or classes).";

        var o = new Output(Budget);
        var matches = index.Resolve(type);
        var name = SymbolText.TypeName(type);
        if (matches.Count == 0)
        {
            o.Line($"{name} has no IServiceCollection registration in the solution ({Output.Plural(index.All.Count, "registration")} scanned).");
            if (type.TypeKind is TypeKind.Interface || type.IsAbstract)
            {
                var impls = type.TypeKind == TypeKind.Interface
                    ? await SymbolFinder.FindImplementationsAsync(type, view.Solution, transitive: true, cancellationToken: ct).ConfigureAwait(false)
                    : await SymbolFinder.FindDerivedClassesAsync(type, view.Solution, transitive: true, cancellationToken: ct).ConfigureAwait(false);
                var list = SymbolResolver.Dedupe(impls).OrderBy(i => SymbolText.Id(i), StringComparer.Ordinal).Take(10).ToList();
                if (list.Count > 0)
                    o.Line("Implementations (unregistered, or registered by convention/assembly scanning): " +
                        string.Join(", ", list.Select(i => $"{SymbolText.TypeName((INamedTypeSymbol)i)} {view.Format(i)}")));
            }
        }
        else
        {
            o.Line($"{name} resolves to:");
            foreach (var r in matches)
            {
                var impl = r.Implementation is null ? "(options)" : $"{SymbolText.TypeName(r.Implementation)}  {view.Format(r.Implementation)}";
                o.Line($"  {Output.Pad(r.Lifetime, 10)}{impl}");
                var where = $"    registered {view.Format(r.Location)}";
                if (r.Kind is not ("type" or "try-type")) where += $" [{r.Kind}]";
                if (r.Via is not null) where += $" via {r.Via}";
                o.Line(where);
            }

            if (matches.Count(m => !m.Kind.StartsWith("try-", StringComparison.Ordinal) && m.Kind != "enumerable") > 1)
                o.Line($"{matches.Count} registrations: injecting {name} gets the last one registered; IEnumerable<{name}> gets all.");
        }

        var injected = await ConstructorInjectionSitesAsync(view, type, ct).ConfigureAwait(false);
        if (injected.Count > 0)
        {
            o.Line($"injected into ({injected.Count} constructor{(injected.Count == 1 ? "" : "s")}):");
            foreach (var (owner, location, isTest) in injected)
                o.Line($"  {owner}  {location}{(isTest ? " [test]" : "")}");
        }
        else
        {
            o.Line("not taken by any constructor in the solution (may be resolved via IServiceProvider or a method parameter).");
        }

        return o.Render();
    }

    /// <summary>Constructors (including primary constructors) with a parameter of the given type (any closed form of a generic).</summary>
    private static async Task<List<(string Owner, string Location, bool IsTest)>> ConstructorInjectionSitesAsync(
        SolutionView view, INamedTypeSymbol type, CancellationToken ct)
    {
        var found = await SymbolFinder.FindReferencesAsync(type.OriginalDefinition, view.Solution, ct).ConfigureAwait(false);
        var sites = new Dictionary<string, (string Owner, string Location, bool IsTest)>(StringComparer.Ordinal);
        foreach (var referenced in found)
        {
            foreach (var location in referenced.Locations)
            {
                if (location.IsImplicit || location.Location.SourceTree is not { } tree) continue;
                var root = await tree.GetRootAsync(ct).ConfigureAwait(false);
                var node = root.FindNode(location.Location.SourceSpan, getInnermostNodeForTie: true);
                var parameter = node.AncestorsAndSelf().OfType<ParameterSyntax>().FirstOrDefault();
                if (parameter?.Parent?.Parent is not (ConstructorDeclarationSyntax or TypeDeclarationSyntax)) continue;
                var ownerType = parameter.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                if (ownerType is null) continue;

                var formatted = view.Format(parameter.GetLocation());
                sites.TryAdd(formatted, (ownerType.Identifier.ValueText, formatted, view.IsTestProject(location.Document.Project)));
            }
        }

        return sites.Values.OrderBy(s => s.Location, StringComparer.Ordinal).ToList();
    }

    /// <summary>MediatR-style messages: which handler(s) process each and where it is sent/published.</summary>
    public Task<string> MessageHandlersAsync(string? message = null, int limit = 100, CancellationToken ct = default) => GuardWithIndex(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var index = await MessageHandlerIndex.GetAsync(view, ct).ConfigureAwait(false);
        var bus = await BusIndex.GetAsync(view, ct).ConfigureAwait(false);

        List<MessageRow> rows;
        if (!string.IsNullOrWhiteSpace(message))
        {
            // Integration events are matched by name: several projects declare their own copy of the type.
            if (BusEventsFor(bus, message) is { Count: > 0 } busEvents)
            {
                var b = new Output(Budget);
                RenderBus(b, view, bus, busEvents, forOneMessage: busEvents.Count == 1, limit);
                return b.Render("Pass message=<event> for one event.");
            }

            var (symbol, problem) = await ResolveOneAsync(view, message, ct).ConfigureAwait(false);
            if (symbol is null) return problem!;
            if (symbol is not INamedTypeSymbol type)
                return $"{SymbolText.Kind(symbol)} {SymbolText.MemberName(symbol)} is not a message type.";

            // Accept a handler too: show the messages it handles.
            var handled = index.Handlers.Where(h => SymbolText.Id(h.Handler) == SymbolText.Id(type)).Select(h => (ITypeSymbol)h.Message).ToList();
            rows = (handled.Count > 0 ? handled : [type]).Select(m => FrameworkRows.ToRow(view, index, m)).ToList();
        }
        else
        {
            rows = FrameworkRows.FromIndex(view, index);
        }

        var busNames = message is null ? bus.EventNames : [];
        if (busNames.Count == 0)
            return FrameworkRows.RenderMessages(rows, index.Handlers.Count, forOneMessage: message is not null, limit, Budget);

        // Bus events go first, one compact line each, so neither section is cut mid-list on a big solution.
        var o = new Output(rows.Count == 0 ? Budget : Budget / 2);
        RenderBusCompact(o, view, bus, busNames, limit);
        var busText = o.Render("Pass message=<event> for one event.");
        if (rows.Count == 0) return busText;
        var room = Math.Max(Budget / 2, Budget - busText.Length - 1);
        var mediatr = FrameworkRows.RenderMessages(rows, index.Handlers.Count, forOneMessage: false, limit, room);
        if (mediatr.Contains("omitted (output budget)", StringComparison.Ordinal))
            mediatr = FrameworkRows.RenderMessagesCompact(rows, index.Handlers.Count, limit, room);
        return mediatr.TrimEnd('\n') + "\n" + busText;
    }, reader => reader.MessageHandlersAsync(message, limit, Budget, ct));
}
