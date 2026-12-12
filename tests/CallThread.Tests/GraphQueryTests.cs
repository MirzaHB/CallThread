using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class GraphQueryTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Hierarchy_ClassUpAndDown()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("PercentageDiscount", ct: _ct));

    [Fact]
    public async Task Hierarchy_AbstractClassTree()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("DiscountPolicy", "down", _ct));

    [Fact]
    public async Task Hierarchy_InheritedInterfaces()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("Category", "up", _ct));

    [Fact]
    public async Task Hierarchy_BaseInterfaceTree()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("IEntity", ct: _ct));

    [Fact]
    public async Task Hierarchy_InterfaceWithTestDouble()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("IInventoryClient", ct: _ct));

    [Fact]
    public async Task Hierarchy_OverrideMember()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("LoyaltyDiscount.Describe", ct: _ct));

    [Fact]
    public async Task Hierarchy_InterfaceMemberDown()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("ICatalogNode.CountProducts", ct: _ct));

    [Fact]
    public async Task Hierarchy_ImplementingMemberUp()
        => Snapshot.Match(await fixture.Queries.TypeHierarchyAsync("OrderService.PlaceAsync", "up", _ct));

    [Fact]
    public async Task Hierarchy_BadDirection()
        => Assert.StartsWith("Unknown direction", await fixture.Queries.TypeHierarchyAsync("Order", "sideways", _ct), StringComparison.Ordinal);

    [Fact]
    public async Task Callers_ThroughInterfaceToEntryPoints()
        => Snapshot.Match(await fixture.Queries.CallersAsync("OrderService.PlaceAsync", ct: _ct));

    [Fact]
    public async Task Callers_WithTests()
        => Snapshot.Match(await fixture.Queries.CallersAsync("OrderValidator.Validate", depth: 3, includeTests: true, ct: _ct));

    [Fact]
    public async Task Callers_DirectRecursion()
        => Snapshot.Match(await fixture.Queries.CallersAsync("Category.Depth", depth: 3, ct: _ct));

    [Fact]
    public async Task Callers_ViaAbstractBase()
        => Snapshot.Match(await fixture.Queries.CallersAsync("Product.CountProducts", depth: 3, ct: _ct));

    [Fact]
    public async Task Callers_TypeIsRejected()
        => Assert.Contains("use find_references", await fixture.Queries.CallersAsync("Order", ct: _ct), StringComparison.Ordinal);

    [Fact]
    public async Task Callees_FollowsSingleImplementation()
        => Snapshot.Match(await fixture.Queries.CalleesAsync("OrdersController.Create", depth: 3, ct: _ct));

    [Fact]
    public async Task Callees_WithExternal()
        => Snapshot.Match(await fixture.Queries.CalleesAsync("OrderService.PlaceAsync", depth: 1, includeExternal: true, ct: _ct));

    [Fact]
    public async Task Callees_Recursion()
        => Snapshot.Match(await fixture.Queries.CalleesAsync("Category.CountProducts", depth: 3, ct: _ct));

    [Fact]
    public async Task Callees_InterfaceMemberWithOneImplementation()
        => Snapshot.Match(await fixture.Queries.CalleesAsync("IOrderService.PlaceAsync", depth: 1, ct: _ct));

    [Fact]
    public async Task Callees_LimitTruncates()
        => Snapshot.Match(await fixture.Queries.CalleesAsync("OrderService.PlaceAsync", depth: 2, includeExternal: true, limit: 4, ct: _ct));
}
