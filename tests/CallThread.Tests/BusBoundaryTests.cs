using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// Integration events on a message bus (eShop's RabbitMQ pattern): each service declares its own copy of
/// an event, so handlers are matched by event name across projects, and trace_flow continues from a
/// publish into every handler.
/// </summary>
/// <remarks>The fixture lives outside tests/fixtures so solution discovery there still finds only SampleShop.</remarks>
public sealed class BusBoundaryTests(BusFixture fixture) : IClassFixture<BusFixture>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly CodeQueries _queries = fixture.Queries;

    private static void AssertHas(string expected, string text, StringComparison comparison)
        => Assert.True(text.Contains(expected, comparison), $"Expected:\n{expected}\nin:\n{text}");

    private static void AssertLacks(string unexpected, string text, StringComparison comparison)
        => Assert.False(text.Contains(unexpected, comparison), $"Unexpected:\n{unexpected}\nin:\n{text}");

    [Fact]
    public async Task MessageHandlers_ListsHandlersInEveryServiceByEventName()
    {
        var text = await _queries.MessageHandlersAsync("OrderPaidIntegrationEvent", ct: _ct);
        AssertHas("event  OrderPaidIntegrationEvent  (declared in Catalog, Ordering, Webhooks)", text, StringComparison.Ordinal);
        AssertHas("⇒ Catalog: OrderPaidIntegrationEventHandler.Handle  src/Catalog/Catalog.cs:9  subscribed src/Catalog/Catalog.cs:15", text, StringComparison.Ordinal);
        AssertHas("⇒ Webhooks: OrderPaidIntegrationEventHandler.Handle", text, StringComparison.Ordinal);
        AssertHas("published from PaymentService.MarkPaidAsync  src/Ordering/Ordering.cs:17", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MessageHandlers_All_HasBusSectionAndDynamicPublishes()
    {
        var text = await _queries.MessageHandlersAsync(ct: _ct);
        AssertLacks("No MediatR-style handlers", text, StringComparison.Ordinal);
        AssertHas("integration events (message bus, matched by name across projects): 3 events, 3 handlers", text, StringComparison.Ordinal);
        AssertHas("OrderCancelledIntegrationEvent  ⇒ ⚠ no handler · published in Ordering", text, StringComparison.Ordinal);
        AssertHas("OrderPaidIntegrationEvent  ⇒ 2 handlers in Catalog, Webhooks · published in Ordering", text, StringComparison.Ordinal);
        AssertHas("PublishAsync(IntegrationEvent) from PaymentService.PublishThroughBaseAsync", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MessageHandlers_ByHandlerClass_ShowsItsEvent()
    {
        var text = await _queries.MessageHandlersAsync("OrderShippedIntegrationEventHandler", ct: _ct);
        AssertHas("event  OrderShippedIntegrationEvent", text, StringComparison.Ordinal);
        AssertHas("⇒ Webhooks: OrderShippedIntegrationEventHandler.Handle", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TraceFlow_FollowsPublishIntoEveryHandler()
    {
        var text = await _queries.TraceFlowAsync("PaymentService.MarkPaidAsync", ct: _ct);
        AssertHas("[bus] publish OrderPaidIntegrationEvent", text, StringComparison.Ordinal);
        AssertHas("⇒ Catalog: OrderPaidIntegrationEventHandler.Handle (matched by name)", text, StringComparison.Ordinal);
        AssertHas("⇒ Webhooks: OrderPaidIntegrationEventHandler.Handle (matched by name)", text, StringComparison.Ordinal);
        AssertHas("WebhookSender.SendAsync", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TraceFlow_PublishThroughBaseType_UsesEventCreatedAlongPath()
    {
        var text = await _queries.TraceFlowAsync("PaymentService.ShipAsync", ct: _ct);
        AssertHas("[bus] publish OrderShippedIntegrationEvent (created along this path; medium confidence) ⇒ Webhooks: OrderShippedIntegrationEventHandler.Handle (matched by name)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TraceFlow_EventWithoutHandler_SaysSo()
    {
        var text = await _queries.TraceFlowAsync("PaymentService.CancelAsync", ct: _ct);
        AssertHas("[bus] publish OrderCancelledIntegrationEvent ⇒ (no handler found in the solution)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TraceFlow_FromEventName_BranchesToEveryHandler()
    {
        var text = await _queries.TraceFlowAsync("OrderPaidIntegrationEvent", ct: _ct);
        AssertHas("OrderPaidIntegrationEvent (bus event, matched by name) ⇒ Catalog: OrderPaidIntegrationEventHandler.Handle, Webhooks: OrderPaidIntegrationEventHandler.Handle", text, StringComparison.Ordinal);
    }
}

/// <summary>Restores and loads the Bus fixture once for all tests in the class.</summary>
public sealed class BusFixture : IAsyncLifetime
{
    private static readonly string FixtureDirectory = Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures-boundaries", "Bus");

    private readonly CancellationToken _ct = CancellationToken.None;
    private string _dir = "";

    public CodeQueries Queries { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "callthread-bus-" + Guid.NewGuid().ToString("N")[..8]);
        Copy(FixtureDirectory, _dir);
        await RunAsync("dotnet", "restore Bus.slnx --verbosity quiet", _dir);
        var host = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(_dir, "Bus.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = false,
        });
        await host.GetSolutionAsync(_ct);
        Queries = new CodeQueries(host);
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
