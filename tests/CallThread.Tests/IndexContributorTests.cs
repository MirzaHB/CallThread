using Microsoft.Data.Sqlite;
using CallThread.Core.Queries;
using CallThread.Core.Symbols;
using CallThread.Core.Workspace;
using CallThread.Index;
using CallThread.Index.Contributors;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>Framework facts (endpoints, DI, messages) written to the SQLite index and served from it at cold start.</summary>
public sealed class IndexContributorTests(IndexTestFixture fixture) : IClassFixture<IndexTestFixture>
{
    private const string ColdHeader = "(from index built ";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private TempSampleShop Shop => fixture.Shop;

    private async Task<IndexStore> BuildIndexAsync()
    {
        var store = new IndexStore(Path.Combine(Shop.Directory, ".callthread-test", Guid.NewGuid().ToString("N")[..8] + ".db"));
        var view = new SolutionView(await Shop.Host.GetSolutionAsync(_ct), Shop.Host.RootDirectory);
        await new IndexBuilder(store, MessageHandlerContributor.All).BuildAsync(view, _ct);
        return store;
    }

    private static long Count(IndexStore store, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={store.Path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task Contributors_WriteEndpointsRegistrationsAndHandlers()
    {
        var store = await BuildIndexAsync();

        Assert.Equal(1, Count(store, """
            SELECT COUNT(*) FROM endpoints WHERE verb = 'POST' AND route = '/api/orders' AND kind = 'controller'
              AND handler_display = 'OrdersController.Create' AND handler_id LIKE 'M:Shop.Api.Controllers.OrdersController.Create(%'
              AND project = 'Shop.Api'
            """));
        Assert.Equal(1, Count(store, """
            SELECT COUNT(*) FROM di_registrations WHERE service_id = 'T:Shop.Application.IOrderService'
              AND impl_id = 'T:Shop.Application.OrderService' AND lifetime = 'Scoped' AND via LIKE 'AddApplication%'
            """));
        Assert.Equal(2, Count(store, "SELECT COUNT(*) FROM message_handlers WHERE message_id = 'T:Shop.Application.Orders.OrderPlaced'"));
        Assert.Equal(1, Count(store, "SELECT COUNT(*) FROM messages WHERE message_id = 'T:Shop.Application.Orders.OrderPlaced' AND kind = 'notification'"));
        Assert.Equal(1, Count(store, "SELECT COUNT(*) FROM message_dispatches WHERE message_id = 'T:Shop.Application.Orders.OrderPlaced' AND verb = 'published'"));
    }

    [Fact]
    public async Task Contributors_RewriteTheirRowsOnRebuild()
    {
        var store = await BuildIndexAsync();
        var endpoints = Count(store, "SELECT COUNT(*) FROM endpoints");

        // A second full pass over an unchanged solution must not duplicate rows.
        var view = new SolutionView(await Shop.Host.GetSolutionAsync(_ct), Shop.Host.RootDirectory);
        var store2 = new IndexStore(store.Path);
        await new IndexBuilder(store2, MessageHandlerContributor.All).BuildAsync(view, _ct);
        Assert.Equal(endpoints, Count(store2, "SELECT COUNT(*) FROM endpoints"));
    }

    [Fact]
    public async Task ColdStart_FrameworkToolsAnswerFromIndex_WithLiveText()
    {
        var store = await BuildIndexAsync();
        var live = Shop.Queries;

        using var cold = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(Shop.Directory, "SampleShop.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = false,
        });
        var queries = new CodeQueries(cold, new IndexReader(store));

        // Each pair: (cold answer, live answer). The cold one must be the live text under a one-line header.
        var cases = new (Func<CodeQueries, Task<string>> Call, string Name)[]
        {
            (q => q.EndpointsAsync(ct: _ct), "endpoints"),
            (q => q.EndpointsAsync("POST /api/orders", ct: _ct), "endpoints POST /api/orders"),
            (q => q.EndpointsAsync("/api/orders/3f2c/reorder", ct: _ct), "endpoints by URL"),
            (q => q.EndpointsAsync(project: "shop.api", limit: 2, ct: _ct), "endpoints project+limit"),
            (q => q.EndpointsAsync("nothing-here", ct: _ct), "endpoints no match"),
            (q => q.DiRegistrationsAsync(ct: _ct), "di_registrations"),
            (q => q.DiRegistrationsAsync(project: "Shop.Application", ct: _ct), "di_registrations project"),
            (q => q.MessageHandlersAsync(ct: _ct), "message_handlers"),
            (q => q.MessageHandlersAsync("OrderPlaced", ct: _ct), "message_handlers OrderPlaced"),
            (q => q.MessageHandlersAsync("PlaceOrderHandler", ct: _ct), "message_handlers by handler"),
        };

        // Ask everything cold first (the cold workspace starts loading on the first call), then compare.
        var coldAnswers = new List<string>();
        foreach (var (call, _) in cases)
            coldAnswers.Add(await call(queries));

        for (var i = 0; i < cases.Length; i++)
        {
            var (call, name) = cases[i];
            var fromIndex = coldAnswers[i];
            Assert.True(fromIndex.StartsWith(ColdHeader, StringComparison.Ordinal), $"{name} did not answer from the index:\n{fromIndex}");
            var expected = await call(live);
            Assert.Equal(expected, fromIndex[(fromIndex.IndexOf('\n', StringComparison.Ordinal) + 1)..]);
        }

        // Questions the index can't answer exactly wait for the live workspace instead of guessing.
        var service = await queries.DiRegistrationsAsync(service: "IOrderService", ct: _ct);
        Assert.False(service.StartsWith(ColdHeader, StringComparison.Ordinal));
        Assert.Contains("IOrderService resolves to:", service, StringComparison.Ordinal);
    }
}
