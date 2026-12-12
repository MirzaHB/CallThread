using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using CallThread.Core.Formatting;
using CallThread.Core.Frameworks;
using CallThread.Core.Symbols;

namespace CallThread.Core.Queries;

public sealed partial class CodeQueries
{
    /// <summary>
    /// Without a service: every DI registration grouped by file. With a service: what it resolves to and
    /// which constructors take it.
    /// </summary>
    public Task<string> DiRegistrationsAsync(string? service = null, string? project = null, int limit = 200, CancellationToken ct = default)
        => Guard(async () =>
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

            var registrations = index.All
                .Where(r => projectFilter is null || view.ProjectOf(r.Location) is { } p && p.FilePath == projectFilter.FilePath)
                .ToList();
            var o = new Output(Budget);
            if (registrations.Count == 0)
            {
                o.Line(projectFilter is null
                    ? "No IServiceCollection registrations found in the solution."
                    : $"No IServiceCollection registrations in {SolutionView.DisplayName(projectFilter)}.");
                return o.Render();
            }

            var files = registrations.GroupBy(r => r.Location.SourceTree?.FilePath).ToList();
            o.Line($"{Output.Plural(registrations.Count, "registration")} in {Output.Plural(files.Count, "file")} (Service ⇒ Implementation)");
            var shown = 0;
            foreach (var file in files)
            {
                var regs = file.ToList();
                var sharedVia = regs.Select(r => r.Via).Distinct().Count() == 1 ? regs[0].Via : null;
                var fileProject = view.ProjectOf(regs[0].Location);
                var header = $"{view.RelativePath(file.Key)}  ({(fileProject is null ? "?" : SolutionView.DisplayName(fileProject))})";
                if (sharedVia is not null) header += $"  via {sharedVia}";
                o.Line(header);
                foreach (var r in regs)
                {
                    if (shown++ >= limit) break;
                    var line = $"  {Output.Pad(LineOf(r.Location).ToString(System.Globalization.CultureInfo.InvariantCulture), 5)}{Output.Pad(r.Lifetime, 10)}{RegistrationText(r)}";
                    if (sharedVia is null && r.Via is not null) line += $"  via {r.Via}";
                    o.Line(line);
                }

                if (shown >= limit) break;
            }

            if (registrations.Count > limit)
                o.Line($"… {registrations.Count - limit} more registrations not listed (limit={limit}).");
            return o.Render("Pass service=<type> for one service, or project=<name>.");
        });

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

    private static string RegistrationText(DiRegistration r)
    {
        var service = SymbolText.TypeName(r.Service);
        var text = r.Implementation is null || SymbolEqualityComparer.Default.Equals(r.Implementation, r.Service)
            ? service
            : $"{service} ⇒ {SymbolText.TypeName(r.Implementation)}";
        return r.Kind is "type" ? text : $"{text}  [{r.Kind}]";
    }

    private static int LineOf(Location location) => location.GetLineSpan().StartLinePosition.Line + 1;

    /// <summary>MediatR-style messages: which handler(s) process each and where it is sent/published.</summary>
    public Task<string> MessageHandlersAsync(string? message = null, int limit = 100, CancellationToken ct = default) => Guard(async () =>
    {
        var view = await ViewAsync(ct).ConfigureAwait(false);
        var index = await MessageHandlerIndex.GetAsync(view, ct).ConfigureAwait(false);

        List<ITypeSymbol> messages;
        if (!string.IsNullOrWhiteSpace(message))
        {
            var (symbol, problem) = await ResolveOneAsync(view, message, ct).ConfigureAwait(false);
            if (symbol is null) return problem!;
            if (symbol is not INamedTypeSymbol type)
                return $"{SymbolText.Kind(symbol)} {SymbolText.MemberName(symbol)} is not a message type.";

            // Accept a handler too: show the messages it handles.
            var handled = index.Handlers.Where(h => SymbolText.Id(h.Handler) == SymbolText.Id(type)).Select(h => (ITypeSymbol)h.Message).ToList();
            messages = handled.Count > 0 ? handled : [type];
        }
        else
        {
            messages = index.Handlers.Select(h => (ITypeSymbol)h.Message)
                .Concat(index.Dispatches.Select(d => d.Message))
                .GroupBy(m => SymbolText.Id(m.OriginalDefinition))
                .Select(g => g.First())
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .ToList();
        }

        var o = new Output(Budget);
        if (messages.Count == 0)
        {
            o.Line("No MediatR-style handlers (IRequestHandler / INotificationHandler / IStreamRequestHandler) or Send/Publish calls found.");
            return o.Render();
        }

        if (message is null)
            o.Line($"{Output.Plural(messages.Count, "message")}, {Output.Plural(index.Handlers.Count, "handler")}");

        foreach (var m in messages.Take(limit))
        {
            var handlers = index.ForMessage(m);
            var dispatches = index.DispatchesOf(m);
            var kind = handlers.Count > 0 ? handlers[0].Kind : dispatches.Count > 0 ? dispatches[0].Kind : "message";
            var response = handlers.FirstOrDefault(h => h.Response is not null)?.Response;
            var head = $"{kind}  {SymbolText.TypeName(m)}";
            if (response is not null) head += $" → {SymbolText.TypeName(response)}";
            o.Line($"{head}  {view.Format(m)}");

            if (handlers.Count == 0) o.Line("  ⚠ no handler found in the solution");
            foreach (var h in handlers)
                o.Line($"  ⇒ {SymbolText.MemberName(h.Handle)}  {view.Format(h.Handle)}{(IsTest(view, h.Handle) ? " [test]" : "")}");

            if (dispatches.Count == 0) o.Line("  never sent/published in the solution");
            foreach (var d in dispatches)
            {
                var verb = d.Kind switch { "notification" => "published", "stream" => "streamed", _ => "sent" };
                var caller = d.Caller is null ? "?" : CallerName(d.Caller);
                o.Line($"  {verb} from {caller}  {view.Format(d.Location)}");
            }
        }

        if (messages.Count > limit)
            o.Line($"… {messages.Count - limit} more messages not listed (limit={limit}).");
        return o.Render("Pass message=<type> for one message.");
    });

    private static bool IsTest(SolutionView view, ISymbol symbol)
        => symbol.Locations.FirstOrDefault(l => l.IsInSource) is { } l && view.ProjectOf(l) is { } p && view.IsTestProject(p);
}
