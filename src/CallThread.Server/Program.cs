using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Index;
using CallThread.Index.Contributors;
using CallThread.Server;

// Build an empty host on purpose: the default builder would read appsettings.json from the
// working directory, which is the user's project, not ours.
args = ServerOptions.NormalizeArgs(args);
var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });
builder.Configuration
    .AddEnvironmentVariables(prefix: "CALLTHREAD_")
    .AddCommandLine(args, ServerOptions.SwitchMappings);

var options = ServerOptions.Bind(builder.Configuration);

// stdout carries the MCP protocol, so every log line must go to stderr.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(options.LogLevel);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(options.Workspace);
builder.Services.AddSingleton<WorkspaceHost>();
if (options.Index.Enabled)
{
    // Persisted index (.callthread/index.db): instant answers while the workspace loads.
    builder.Services.AddSingleton(options.Index);
    builder.Services.AddSingleton(sp => new IndexStore(
        options.Index.Path ?? IndexOptions.DefaultPath(sp.GetRequiredService<WorkspaceHost>().RootDirectory)));
    builder.Services.AddSingleton<IIndexReader, IndexReader>();
    // Framework facts (endpoints, DI registrations, messages) so those tools can answer from the index too.
    builder.Services.AddSingleton<IIndexContributor, EndpointContributor>();
    builder.Services.AddSingleton<IIndexContributor, DiContributor>();
    builder.Services.AddSingleton<IIndexContributor, MessageHandlerContributor>();
    builder.Services.AddSingleton(sp => new IndexBuilder(sp.GetRequiredService<IndexStore>(), sp.GetServices<IIndexContributor>()));
    builder.Services.AddSingleton(sp => new IndexService(
        sp.GetRequiredService<WorkspaceHost>(), sp.GetRequiredService<IndexBuilder>(), options.Index, sp.GetService<ILogger<IndexService>>())
    {
        RunAfter = () => sp.GetRequiredService<WorkspaceWarmup>().Current,
    });
}

builder.Services.AddSingleton<CodeQueries>();
builder.Services.AddSingleton<WorkspaceWarmup>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkspaceWarmup>());
if (options.Index.Enabled)
    builder.Services.AddHostedService(sp => sp.GetRequiredService<IndexService>());

builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "callthread", Version = ServerOptions.Version };
        o.ServerInstructions = ServerOptions.Instructions;
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (request, cancellationToken) =>
    {
        // Only the list is filtered: the VS Code extension calls change_impact by name.
        var result = await next(request, cancellationToken).ConfigureAwait(false);
        result.Tools = [.. result.Tools.Where(t => options.Lists(t.Name))];
        return result;
    }));

await builder.Build().RunAsync().ConfigureAwait(false);
