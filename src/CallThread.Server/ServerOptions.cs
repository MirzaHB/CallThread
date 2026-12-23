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
        "For C# (.cs) code questions (where X is defined, who uses or calls it, what implements it, how an endpoint or feature flows, " +
        "DI and message wiring, what a change breaks) call these tools before grep or reading files; start feature questions with trace_flow " +
        "(it follows HTTP, gRPC, message-bus, SignalR and C# event links across projects). " +
        "Make independent calls in the same turn, and pass every symbol you need to one get_source call. " +
        "Symbols are names (OrderService.PlaceAsync), ids or path:line from results; prefix a project ('Catalog.API: X.Handle') " +
        "when a name exists in several services. Paths are relative to the solution folder.";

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
