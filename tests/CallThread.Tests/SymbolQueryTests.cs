using CallThread.Tests.Infrastructure;
using CallThread.Core.Queries;

namespace CallThread.Tests;

public sealed class SymbolQueryTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task FindSymbol_RanksExactTypeFirst()
        => Snapshot.Match(await fixture.Queries.FindSymbolAsync("Order", ct: _ct));

    [Fact]
    public async Task FindSymbol_CamelHumpAndKindFilter()
        => Snapshot.Match(await fixture.Queries.FindSymbolAsync("OrdSer", kind: "type", ct: _ct));

    [Fact]
    public async Task FindSymbol_QualifiedName()
        => Snapshot.Match(await fixture.Queries.FindSymbolAsync("OrderService.Place", ct: _ct));

    [Fact]
    public async Task FindSymbol_ProjectFilterAndLimit()
        => Snapshot.Match(await fixture.Queries.FindSymbolAsync("Order", project: "Shop.Domain", limit: 3, ct: _ct));

    [Fact]
    public async Task FindSymbol_Constructors()
        => Snapshot.Match(await fixture.Queries.FindSymbolAsync("OrderService", kind: "ctor", ct: _ct));

    [Fact]
    public async Task FindSymbol_NoMatch()
        => Snapshot.Match(await fixture.Queries.FindSymbolAsync("Zebra", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_PartialClass()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("Order", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_ClassWithPrimaryCtorAndInterface()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("OrderService", members: "all", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_ControllerAttributes()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("OrdersController", members: "none", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_InterfaceMemberImplementation()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("OrderService.PlaceAsync", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_Override()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("LoyaltyDiscount.Describe", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_Record()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("OrderLine", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_ById()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("M:Shop.Domain.Orders.Order.Cancel(System.String)", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_Ambiguous()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("Describe", ct: _ct));

    [Fact]
    public async Task DescribeSymbol_NotFoundSuggests()
        => Snapshot.Match(await fixture.Queries.DescribeSymbolAsync("OrderServce", ct: _ct));

    [Fact]
    public async Task FileOutline_RelativePath()
        => Snapshot.Match(await fixture.Queries.FileOutlineAsync("src/Shop.Application/OrderService.cs", _ct));

    [Fact]
    public async Task FileOutline_SuffixWithEnumAndRecords()
        => Snapshot.Match(await fixture.Queries.FileOutlineAsync("Order.Status.cs", _ct));

    [Fact]
    public async Task FileOutline_TopLevelProgram()
        => Snapshot.Match(await fixture.Queries.FileOutlineAsync("Shop.Api/Program.cs", _ct));

    [Fact]
    public async Task FileOutline_Missing()
        => Snapshot.Match(await fixture.Queries.FileOutlineAsync("OrderServic.cs", _ct));

    [Fact]
    public async Task GetSource_Method()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("OrderService.PlaceAsync", ct: _ct));

    [Fact]
    public async Task GetSource_PartialType()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("Order", ct: _ct));

    [Fact]
    public async Task GetSource_Field()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("InMemoryOrderRepository._orders", ct: _ct));

    [Fact]
    public async Task GetSource_Truncated()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("OrdersController", maxLines: 10, ct: _ct));

    [Fact]
    public async Task GetSource_OverloadByParameters()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("OrderValidator.Validate(OrderRequest)", ct: _ct));

    [Fact]
    public async Task GetSource_ByPrintedIdWithoutReturnType()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("M:Shop.Domain.Pricing.LoyaltyDiscount.Describe", ct: _ct));

    [Fact]
    public async Task GetSource_Batch()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("OrderService.PlaceAsync, InMemoryOrderRepository._orders, NoSuchThing", ct: _ct));

    [Fact]
    public async Task GetSource_BatchSharesLineBudget()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("OrderService.PlaceAsync\nOrdersController", maxLines: 25, ct: _ct));

    [Fact]
    public async Task GetSource_WithContext()
        => Snapshot.Match(await fixture.Queries.GetSourceAsync("InMemoryOrderRepository.AddAsync", context: true, ct: _ct));

    [Fact]
    public void SplitSymbolList_KeepsCommasInsideGenericsAndParameters()
        => Assert.Equal(
            ["OrderValidator.Validate(OrderRequest, int)", "IdentifiedCommand<T, R>", "Order"],
            CodeQueries.SplitSymbolList("OrderValidator.Validate(OrderRequest, int), IdentifiedCommand<T, R>;\n Order, Order"));
}
