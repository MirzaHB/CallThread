using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// trace_flow follows a generated gRPC client call to the server class overriding the generated
/// base (field test: eShop's WebApp → Basket.API stopped at BasketGrpc.cs [generated]).
/// </summary>
/// <remarks>The fixture lives outside tests/fixtures so solution discovery there still finds only SampleShop.</remarks>
public sealed class GrpcBoundaryTests : IAsyncLifetime
{
    private static readonly string FixtureDirectory = Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures-boundaries", "Grpc");

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private string _dir = "";
    private CodeQueries _queries = null!;

    public async ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "callthread-grpc-" + Guid.NewGuid().ToString("N")[..8]);
        Copy(FixtureDirectory, _dir);
        await RunAsync("dotnet", "restore Grpc.slnx --verbosity quiet", _dir);
        var host = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(_dir, "Grpc.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = false,
        });
        await host.GetSolutionAsync(_ct);
        _queries = new CodeQueries(host);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task UnaryAsyncCall_ContinuesIntoServerImplementation()
    {
        var trace = await _queries.TraceFlowAsync("ThingClient.GetNameAsync", ct: _ct);
        Assert.Contains("[gRPC] Things/GetThing ⇒ Things.Server: ThingsService.GetThing  src/Things.Server/ThingsService.cs:", trace, StringComparison.Ordinal);
        Assert.Contains("ThingStore.Load", trace, StringComparison.Ordinal);
        Assert.DoesNotContain("ThingsClient", trace, StringComparison.Ordinal); // no walk into the generated client
    }

    [Fact]
    public async Task SyncAndStreamingCalls_LinkToo()
    {
        Assert.Contains("[gRPC] Things/GetThing ⇒ Things.Server: ThingsService.GetThing", await _queries.TraceFlowAsync("ThingClient.GetNameSync", ct: _ct), StringComparison.Ordinal);
        Assert.Contains("[gRPC] Things/WatchThings ⇒ Things.Server: ThingsService.WatchThings", await _queries.TraceFlowAsync("ThingClient.Watch", ct: _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RpcWithoutServerOverride_SaysSo()
    {
        var trace = await _queries.TraceFlowAsync("ThingClient.PingAsync", ct: _ct);
        Assert.Contains("[gRPC] Things/Ping (no server implementation in the solution)", trace, StringComparison.Ordinal);
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var sub in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(sub);
            if (name is "bin" or "obj" or ".callthread") continue;
            Copy(sub, Path.Combine(target, name));
        }
    }

    private async Task RunAsync(string file, string args, string cwd)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync(_ct);
        var stderr = process.StandardError.ReadToEndAsync(_ct);
        await process.WaitForExitAsync(_ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{file} {args} failed:\n{await stdout}\n{await stderr}");
    }
}
