using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using CallThread.Core.Workspace;
using CallThread.Index;

namespace CallThread.Server;

/// <summary>Command-line / environment settings. Env vars use the CALLTHREAD_ prefix (e.g. CALLTHREAD_SOLUTION).</summary>
internal sealed record ServerOptions(WorkspaceOptions Workspace, IndexOptions Index, LogLevel LogLevel, IReadOnlySet<string>? Tools, bool WarmUp)
{
    /// <summary>
    /// The tools listed by default. In live sessions (benchmarks/README.md) exact usage and caller lookups were
    /// what paid off, and every extra tool is one more thing for the model to choose wrongly.
    /// </summary>
    public static readonly IReadOnlySet<string> CoreTools =
        new HashSet<string>(StringComparer.Ordinal) { "find_references", "callers", "find_symbol", "get_source", "trace_flow" };

    /// <summary>Whether a tool is listed to clients. Unlisted tools still answer when called by name.</summary>
    public bool Lists(string tool) => Tools?.Contains(tool) ?? true;

    /// <summary>"core" (default), "all" (null: no filter), or tool names separated by commas; "core,endpoints" adds to core.</summary>
    internal static IReadOnlySet<string>? ParseTools(string? value)
    {
        var names = (value ?? "core").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.ToLowerInvariant()).ToList();
        if (names.Contains("all")) return null;
        if (names.Count == 0) return CoreTools;
        return names.SelectMany(n => n == "core" ? CoreTools : (IEnumerable<string>)[n]).ToHashSet(StringComparer.Ordinal);
    }

    public static readonly Dictionary<string, string> SwitchMappings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-s"] = "solution",
        ["--solution"] = "solution",
        ["--max-output"] = "maxOutput",
        ["--log-level"] = "logLevel",
        ["--watch"] = "watch",
        ["--index"] = "index",
        ["--index-path"] = "indexPath",
        ["--tools"] = "tools",
        ["--warmup"] = "warmup",
    };

    /// <summary>Turns value-less flags into key=value pairs the configuration binder understands.</summary>
    public static string[] NormalizeArgs(string[] args)
        => [.. args.Select(a => a.ToLowerInvariant() switch
        {
            "--no-watch" => "--watch=false",
            "--no-index" => "--index=false",
            "--no-warmup" => "--warmup=false",
            _ => a,
        })];

    public static string Version { get; } =
        typeof(ServerOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public const string Instructions =
        "The C# compiler's view of this solution. Use it when you need exactly who uses or calls a C# symbol: callers, usages, " +
        "a specific overload, what a rename or signature change touches, or which user actions reach a method. Text search misses calls " +
        "through interfaces and mixes up same-named members; these answers are complete for the loaded projects, so don't check them again with grep. " +
        "For a flow from a known endpoint, method, message or event, trace_flow follows DI, handlers and cross-service calls. " +
        "Use grep and file reads as usual for everything else: strings, config, markup, or a file you already know. " +
        "Pass every symbol you need to one get_source call. Symbols are names (OrderService.PlaceAsync), ids or path:line from results; " +
        "prefix a project ('Catalog.API: X.Handle') when a name exists in several services.";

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
        return new ServerOptions(workspace, index, level, ParseTools(config["tools"]),
            WarmUp: !bool.TryParse(config["warmup"], out var warmUp) || warmUp);
    }
}
