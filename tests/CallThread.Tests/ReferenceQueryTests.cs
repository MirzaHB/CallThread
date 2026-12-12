using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class ReferenceQueryTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task References_InterfaceMethod()
        => Snapshot.Match(await fixture.Queries.FindReferencesAsync("IOrderService.PlaceAsync", ct: _ct));

    [Fact]
    public async Task References_ImplementationIncludesCallsViaInterface()
        => Snapshot.Match(await fixture.Queries.FindReferencesAsync("OrderService.PlaceAsync", ct: _ct));

    [Fact]
    public async Task References_ImplementationWithTests()
        => Snapshot.Match(await fixture.Queries.FindReferencesAsync("OrderService.PlaceAsync", includeTests: true, ct: _ct));

    [Fact]
    public async Task References_Type()
        => Snapshot.Match(await fixture.Queries.FindReferencesAsync("Order", ct: _ct));

    [Fact]
    public async Task References_Property()
        => Snapshot.Match(await fixture.Queries.FindReferencesAsync("Order.Status", includeTests: true, ct: _ct));

    [Fact]
    public async Task References_ShowCodeAndProjectFilter()
        => Snapshot.Match(await fixture.Queries.FindReferencesAsync("IOrderService.GetAsync", project: "Shop.Api", showCode: true, ct: _ct));

    [Fact]
    public async Task References_UnknownProject()
    {
        var result = await fixture.Queries.FindReferencesAsync("Order", project: "Nope", ct: _ct);
        Assert.StartsWith("No project named 'Nope'.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task References_ByExactId()
    {
        var byName = await fixture.Queries.FindReferencesAsync("OrderValidator.Validate", ct: _ct);
        var byId = await fixture.Queries.FindReferencesAsync(
            "M:Shop.Domain.Orders.OrderValidator.Validate(Shop.Domain.Orders.OrderRequest)", ct: _ct);
        Assert.Equal(byName, byId);
    }

    [Fact]
    public async Task Implementations_Interface()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("IOrderService", _ct));

    [Fact]
    public async Task Implementations_InterfaceWithTestDouble()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("IInventoryClient", _ct));

    [Fact]
    public async Task Implementations_InterfaceMember()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("IInventoryClient.ReserveAsync", _ct));

    [Fact]
    public async Task Implementations_AbstractClassIsTransitive()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("DiscountPolicy", _ct));

    [Fact]
    public async Task Implementations_AbstractMember()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("DiscountPolicy.Apply", _ct));

    [Fact]
    public async Task Implementations_VirtualMember()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("DiscountPolicy.Describe", _ct));

    [Fact]
    public async Task Implementations_NonVirtualMember()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("Order.MarkPlaced", _ct));

    [Fact]
    public async Task Implementations_SealedClass()
        => Snapshot.Match(await fixture.Queries.FindImplementationsAsync("OrderService", _ct));
}
