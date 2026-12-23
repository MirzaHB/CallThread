using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class FlowQueryTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TraceFlow_FromEndpoint()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("POST /api/orders", ct: _ct));

    [Fact]
    public async Task TraceFlow_HidesGettersButIncludeExternalShowsThem()
    {
        var plain = await fixture.Queries.TraceFlowAsync("POST /api/orders", ct: _ct);
        Assert.DoesNotContain("Order.Subtotal [get]", plain, StringComparison.Ordinal);
        Assert.Contains("helper calls hidden (getters, static helpers, exception constructors)", plain, StringComparison.Ordinal);
        // A static factory outside helper/extension classes carries a decision and stays visible.
        Assert.Contains("DiscountPolicies.FromCode", plain, StringComparison.Ordinal);

        var all = await fixture.Queries.TraceFlowAsync("POST /api/orders", includeExternal: true, ct: _ct);
        Assert.Contains("Order.Subtotal [get]", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TraceFlow_FromConcreteUrl()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("GET /api/orders/3f2c9a", ct: _ct));

    [Fact]
    public async Task TraceFlow_RouteWithoutVerb()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("/api/orders", ct: _ct));

    [Fact]
    public async Task TraceFlow_AmbiguousRoute()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("/catalog", ct: _ct));

    [Fact]
    public async Task TraceFlow_LambdaEndpointWithSingleCall()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("GET /api/catalog/books", ct: _ct));

    [Fact]
    public async Task TraceFlow_MessageWithOneHandler()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("PlaceOrderCommand", depth: 2, ct: _ct));

    [Fact]
    public async Task TraceFlow_NotificationWithSeveralHandlers()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("OrderPlaced", ct: _ct));

    [Fact]
    public async Task TraceFlow_HostedServiceSendsCommand()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("RecurringOrderJob.ExecuteAsync", depth: 3, ct: _ct));

    [Fact]
    public async Task TraceFlow_EfAccessUsesReceiverContext()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("EfOrderRepository.AddAsync", ct: _ct));

    [Fact]
    public async Task TraceFlow_EfQuery()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("EfOrderRepository.FindAsync", ct: _ct));

    [Fact]
    public async Task TraceFlow_HttpOut()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("HttpInventoryClient.ReserveAsync", ct: _ct));

    [Fact]
    public async Task TraceFlow_InterfaceStartResolvedByDi()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("IOrderService.GetAsync", ct: _ct));

    [Fact]
    public async Task TraceFlow_Recursion()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("Category.Depth", ct: _ct));

    [Fact]
    public async Task TraceFlow_WithExternal()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("EfOrderRepository.AddAsync", includeExternal: true, ct: _ct));

    [Fact]
    public async Task TraceFlow_TypeIsNotAStart()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("OrderValidator", ct: _ct));

    [Fact]
    public async Task TraceFlow_FromHostedServiceType()
    {
        var text = await fixture.Queries.TraceFlowAsync("RecurringOrderJob", depth: 3, ct: _ct);
        Assert.StartsWith("RecurringOrderJob (hosted service) → RecurringOrderJob.ExecuteAsync", text, StringComparison.Ordinal);
        Assert.Contains("PlaceOrderHandler.Handle", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TraceFlow_WithBodies()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("POST /api/orders", depth: 2, bodies: true, maxBodyLines: 40, ct: _ct));

    [Fact]
    public async Task TraceFlow_UnknownRoute()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("DELETE /api/nothing/here", ct: _ct));

    [Fact]
    public async Task TraceFlow_LimitTruncates()
        => Snapshot.Match(await fixture.Queries.TraceFlowAsync("POST /api/orders", limit: 4, ct: _ct));

    [Fact]
    public async Task FeatureMap_Orders()
        => Snapshot.Match(await fixture.Queries.FeatureMapAsync("Orders", ct: _ct));

    [Fact]
    public async Task FeatureMap_Catalog()
        => Snapshot.Match(await fixture.Queries.FeatureMapAsync("catalog", ct: _ct));

    [Fact]
    public async Task FeatureMap_NoMatch()
        => Snapshot.Match(await fixture.Queries.FeatureMapAsync("Invoices", ct: _ct));
}
