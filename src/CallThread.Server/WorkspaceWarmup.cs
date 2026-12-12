using Microsoft.Extensions.Hosting;
using CallThread.Core.Workspace;

namespace CallThread.Server;

/// <summary>Starts loading the solution as soon as the server starts, without delaying the MCP handshake.</summary>
internal sealed class WorkspaceWarmup(WorkspaceHost host) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        host.StartLoading();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
