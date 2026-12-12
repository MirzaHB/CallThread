using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// C# events (<c>E += handler</c>, <c>E?.Invoke()</c>) and SignalR (client InvokeAsync ↔ hub method,
/// hub SendAsync ↔ client .On) followed by trace_flow; shapes from the field test's event-driven radar app.
/// </summary>
/// <remarks>The fixture lives outside tests/fixtures so solution discovery there still finds only SampleShop.</remarks>
public sealed class EventBoundaryTests(EventsFixture fixture) : IClassFixture<EventsFixture>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private CodeQueries Queries => fixture.Queries;

    [Fact]
    public async Task TraceFlow_FollowsRaisedEventsToSubscribers()
    {
        var flow = await Queries.TraceFlowAsync("RadialRadarFrameSource.PumpAsync", ct: _ct);

        // EventHandler raised with ?.Invoke, subscribed with a single-call lambda.
        Assert.Contains("├─ [event] RadialRadarFrameSource.StatusChanged ⇒ RadarImageProcessor.LogStatus (lambda in RadarImageProcessor.ctor)", flow, StringComparison.Ordinal);

        // Func<T, Task> raised with .Invoke, subscribed with a method group.
        Assert.Contains("└─ [event] RadialRadarFrameSource.NewFrame ⇒ RadarImageProcessor.OnNewFrameAsync (subscribed in RadarImageProcessor.ctor)", flow, StringComparison.Ordinal);

        // Raised through a local copy (var handler = NewObservation; handler(...)).
        Assert.Contains("[event] RadarImageProcessor.NewObservation ⇒ ObservationStore.Add (subscribed in ObservationStore.ctor)", flow, StringComparison.Ordinal);

        // Two subscribers: a multi-statement lambda (followed into its body) and a single-call lambda.
        Assert.Contains("[event] RadarImageProcessor.ProcessedImage\n", flow.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("⇒ lambda in ObservationStore.ctor  src/Radar.Core/RadarPipeline.cs:61", flow, StringComparison.Ordinal);
        Assert.Contains("ObservationStore.SaveAsync", flow, StringComparison.Ordinal);
        Assert.Contains("⇒ RadarService.BroadcastAsync (lambda in RadarService.ctor)", flow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TraceFlow_StartsFromAnEvent()
    {
        var flow = await Queries.TraceFlowAsync("RadialRadarFrameSource.NewFrame", ct: _ct);
        Assert.StartsWith("event RadialRadarFrameSource.NewFrame ⇒ 1 subscriber  src/Radar.Core/RadarPipeline.cs:12", flow, StringComparison.Ordinal);
        Assert.Contains("└─ RadarImageProcessor.OnNewFrameAsync  src/Radar.Core/RadarPipeline.cs:38", flow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindReferences_OnEvent_ListsSubscribers()
    {
        var refs = await Queries.FindReferencesAsync("RadarImageProcessor.NewObservation", ct: _ct);
        Assert.Contains("Subscribers (2 +=, 1 -=):", refs, StringComparison.Ordinal);
        Assert.Contains("  += ObservationStore.Add  in ObservationStore.ctor  src/Radar.Core/RadarPipeline.cs:58", refs, StringComparison.Ordinal);
        Assert.Contains("  -= ObservationStore.Add  in ObservationStore.ctor  src/Radar.Core/RadarPipeline.cs:59", refs, StringComparison.Ordinal);
        Assert.Contains("All references:", refs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindReferences_OnMethod_HasNoSubscriberSection()
    {
        var refs = await Queries.FindReferencesAsync("ObservationStore.Add", ct: _ct);
        Assert.DoesNotContain("Subscribers", refs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignalR_ClientInvoke_LinksToHubMethod_PickingTheHubByUrl()
    {
        var flow = await Queries.TraceFlowAsync("RadarViewer.StartAsync", ct: _ct);
        Assert.Contains("├─ [SignalR] invoke \"Subscribe\" ⇒ RadarHub.Subscribe (hub /hubs/radar)  src/Radar.Server/Hubs.cs:13", flow, StringComparison.Ordinal);
        Assert.Contains("[SignalR] invoke \"GetFrameCount\" ⇒ RadarHub.GetFrameCount (hub /hubs/radar)", flow, StringComparison.Ordinal);

        // Both hubs have Ping; the connection's WithUrl(".../hubs/radar") picks RadarHub.
        Assert.Contains("[SignalR] invoke \"Ping\" ⇒ RadarHub.Ping (hub /hubs/radar)", flow, StringComparison.Ordinal);
        Assert.DoesNotContain("AmsHub", flow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignalR_RoundTrip_ClientToHubToClientHandler()
    {
        // SendAsync on a client, URL from a const field; hub replies with Clients.All.SendAsync("FlyerUpdated").
        var flow = await Queries.TraceFlowAsync("FlyerClient.SendStateAsync", ct: _ct);
        Assert.Contains("└─ [SignalR] invoke \"HandleFlyerState\" ⇒ AmsHub.HandleFlyerState (hub /hubs/ams)  src/Radar.Server/Hubs.cs:22", flow, StringComparison.Ordinal);
        Assert.Contains("   └─ [SignalR] send \"FlyerUpdated\" to clients ⇒ FlyerClient.Show (lambda in FlyerClient.ctor)", flow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignalR_TypedHubContext_LinksToClientOnHandler()
    {
        var flow = await Queries.TraceFlowAsync("RadarService.BroadcastAsync", ct: _ct);
        Assert.Contains("└─ [SignalR] send \"FrameReady\" to clients ⇒ RadarViewer.OnFrameReady (.On in RadarViewer.ctor)  src/Radar.Client/Viewers.cs:24", flow, StringComparison.Ordinal);
    }
}

/// <summary>The Events fixture copied to a temp folder, restored and loaded once for all tests in the class.</summary>
public sealed class EventsFixture : IAsyncLifetime
{
    private static readonly string FixtureDirectory = Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures-boundaries", "Events");

    private string? _dir;
    private CodeQueries? _queries;

    public CodeQueries Queries => _queries ?? throw new InvalidOperationException("Fixture not initialised.");

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        _dir = Path.Combine(Path.GetTempPath(), "callthread-events-" + Guid.NewGuid().ToString("N")[..8]);
        Copy(FixtureDirectory, _dir);
        await RunAsync("dotnet", "restore Events.slnx --verbosity quiet", _dir, ct);
        var host = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(_dir, "Events.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = false,
        });
        await host.GetSolutionAsync(ct);
        _queries = new CodeQueries(host);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (_dir is not null) Directory.Delete(_dir, recursive: true);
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

    private static async Task RunAsync(string file, string args, string cwd, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{file} {args} failed:\n{await stdout}\n{await stderr}");
    }
}
