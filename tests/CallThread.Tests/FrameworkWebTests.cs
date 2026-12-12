using CallThread.Core.Frameworks;
using CallThread.Core.Symbols;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class FrameworkWebTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<SolutionView> ViewAsync()
        => new(await fixture.Host.GetSolutionAsync(_ct), fixture.Host.RootDirectory);

    [Fact]
    public async Task Endpoints_All()
        => Snapshot.Match(await fixture.Queries.EndpointsAsync(ct: _ct));

    [Fact]
    public async Task Endpoints_FilterByVerbAndConcreteUrl()
        => Snapshot.Match(await fixture.Queries.EndpointsAsync("POST /api/orders/3f2c/reorder", ct: _ct));

    [Fact]
    public async Task Endpoints_FilterByFragment()
        => Snapshot.Match(await fixture.Queries.EndpointsAsync("catalog", ct: _ct));

    [Fact]
    public async Task Endpoints_NoMatch()
        => Snapshot.Match(await fixture.Queries.EndpointsAsync("PUT /api/nothing", ct: _ct));

    [Fact]
    public async Task Endpoints_UnknownProject()
        => Assert.StartsWith("No project named 'Shop.Web'", await fixture.Queries.EndpointsAsync(project: "Shop.Web", ct: _ct), StringComparison.Ordinal);

    [Fact]
    public async Task EndpointIndex_ResolvesGroupPrefixesThroughExtensionMethod()
    {
        var index = await EndpointIndex.GetAsync(await ViewAsync(), _ct);
        var delete = Assert.Single(index.Find("DELETE /api/catalog/admin/{name}"));
        Assert.Equal("minimal", delete.Kind);
        Assert.Contains("auth", delete.Tags);
        Assert.Null(delete.Handler);

        var byName = Assert.Single(index.Find("GET /api/catalog/books"));
        Assert.Equal("FindCategory", byName.Handler?.Name);
    }

    [Fact]
    public async Task EndpointIndex_ForHandler_MatchesById()
    {
        var view = await ViewAsync();
        var index = await EndpointIndex.GetAsync(view, _ct);
        var create = index.All.Single(e => e.HandlerDisplay == "OrdersController.Create");
        var found = index.ForHandler(create.Handler!);
        Assert.Equal("POST", Assert.Single(found).Verb);
        Assert.Equal("/api/orders", found[0].Route);
    }

    [Fact]
    public async Task EfModel_All()
        => Snapshot.Match(await fixture.Queries.EfModelAsync(ct: _ct));

    [Fact]
    public async Task EfModel_EntityFilter()
        => Snapshot.Match(await fixture.Queries.EfModelAsync(entity: "OrderLine", ct: _ct));

    [Fact]
    public async Task EfModel_UnknownContext()
        => Assert.StartsWith("No DbContext named 'Nope'", await fixture.Queries.EfModelAsync(context: "Nope", ct: _ct), StringComparison.Ordinal);

    [Fact]
    public async Task EfModelIndex_IsEntityAndClassify()
    {
        var view = await ViewAsync();
        var index = await EfModelIndex.GetAsync(view, _ct);
        var context = Assert.Single(index.Contexts);
        var order = context.Entities.Single(e => e.Type.Name == "Order").Type;
        Assert.True(index.IsEntity(order));
        Assert.Equal("ShopDbContext", index.ContextFor(order)?.Type.Name);

        var orders = context.Type.GetMembers("Orders").Single();
        var access = EfModelIndex.Classify(orders);
        Assert.Equal("dbset", access?.Kind);
        Assert.Equal("Order", access?.Entity?.Name);

        var save = context.Type.BaseType!.GetMembers("SaveChangesAsync").First();
        Assert.Equal("save", EfModelIndex.Classify(save)?.Kind);
        Assert.Null(EfModelIndex.Classify(order.GetMembers("MarkPlaced").Single()));
    }
}
