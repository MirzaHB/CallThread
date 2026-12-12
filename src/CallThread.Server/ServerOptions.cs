using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using CallThread.Core.Workspace;
using CallThread.Index;

namespace CallThread.Server;

/// <summary>Command-line / environment settings. Env vars use the CALLTHREAD_ prefix (e.g. CALLTHREAD_SOLUTION).</summary>
internal sealed record ServerOptions(WorkspaceOptions Workspace, IndexOptions Index, LogLevel LogLevel)
{
    public static readonly Dictionary<string, string> SwitchMappings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-s"] = "solution",
        ["--solution"] = "solution",
        ["--max-output"] = "maxOutput",
        ["--log-level"] = "logLevel",
        ["--watch"] = "watch",
        ["--index"] = "index",
        ["--index-path"] = "indexPath",
    };

    /// <summary>Turns value-less flags into key=value pairs the configuration binder understands.</summary>
    public static string[] NormalizeArgs(string[] args)
        => [.. args.Select(a => a.ToLowerInvariant() switch
        {
            "--no-watch" => "--watch=false",
            "--no-index" => "--index=false",
            _ => a,
        })];

    public static string Version { get; } =
        typeof(ServerOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public const string Instructions =
        "CallThread answers questions about the C# solution in this folder using the compiler (Roslyn), " +
        "so results are exact and much smaller than reading files. Prefer it over grep/reading files for: " +
        "where a type or member is defined, who references or calls it, what implements an interface or overrides a member, " +
        "class hierarchies (type_hierarchy), and how a feature flows: callers/callees give multi-level call trees that resolve interface calls to their implementations, " +
        "a type's members and signatures, a file's structure, and how projects depend on each other. " +
        "For framework wiring use di_registrations (which class an interface resolves to via IServiceCollection, and its lifetime) " +
        "and message_handlers (MediatR-style Send/Publish → handler). " +
        "For web apps, endpoints maps HTTP routes to their handler methods (start feature traces there) and ef_model shows the EF Core entities and relationships. " +
        "For 'how does feature X work' start with trace_flow (from an endpoint like \"POST /api/orders\", a method or a message type; follows DI, MediatR handlers, EF and HTTP calls in one tree) or feature_map (everything a feature keyword touches). " +
        "Symbols can be passed as simple names (OrderService), qualified names (OrderService.PlaceAsync) or the exact ids " +
        "these tools print (e.g. M:Shop.OrderService.PlaceAsync(Shop.OrderRequest)); reuse printed ids in follow-up calls. " +
        "Use get_source to read just one member's code instead of the whole file. Paths are relative to the solution folder.";

    public static ServerOptions Bind(IConfiguration config)
    {
        var workspace = new WorkspaceOptions { SolutionPath = config["solution"] };
        if (bool.TryParse(config["watch"], out var watch))
            workspace.WatchFiles = watch;
        if (int.TryParse(config["maxOutput"], out var max) && max >= 1000)
            workspace.MaxOutputChars = max;

        var index = new IndexOptions { Path = config["indexPath"] };
        if (bool.TryParse(config["index"], out var useIndex))
            index.Enabled = useIndex;

        var level = Enum.TryParse<LogLevel>(config["logLevel"], ignoreCase: true, out var parsed) ? parsed : LogLevel.Information;
        return new ServerOptions(workspace, index, level);
    }
}
