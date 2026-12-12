using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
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

builder.Services.AddSingleton(options.Workspace);
builder.Services.AddSingleton<WorkspaceHost>();
builder.Services.AddSingleton<CodeQueries>();
builder.Services.AddHostedService<WorkspaceWarmup>();

builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "callthread", Version = ServerOptions.Version };
        o.ServerInstructions = ServerOptions.Instructions;
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync().ConfigureAwait(false);
