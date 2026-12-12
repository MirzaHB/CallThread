using CallThread.Core.Frameworks;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class FrameworkDiTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task DiRegistrations_All()
        => Snapshot.Match(await fixture.Queries.DiRegistrationsAsync(ct: _ct));

    [Fact]
    public async Task DiRegistrations_ProjectFilter()
        => Snapshot.Match(await fixture.Queries.DiRegistrationsAsync(project: "Shop.Api", ct: _ct));

    [Fact]
    public async Task DiRegistrations_InterfaceResolvesThroughExtensionMethod()
        => Snapshot.Match(await fixture.Queries.DiRegistrationsAsync(service: "IOrderService", ct: _ct));

    [Fact]
    public async Task DiRegistrations_OpenGeneric()
        => Snapshot.Match(await fixture.Queries.DiRegistrationsAsync(service: "IRepository", ct: _ct));

    [Fact]
    public async Task DiRegistrations_Factory()
        => Snapshot.Match(await fixture.Queries.DiRegistrationsAsync(service: "IPublisher", ct: _ct));

    [Fact]
    public async Task DiRegistrations_MultipleEnumerableHandlers()
        => Snapshot.Match(await fixture.Queries.DiRegistrationsAsync(service: "INotificationHandler", ct: _ct));

    [Fact]
    public async Task DiRegistrations_Unregistered()
        => Snapshot.Match(await fixture.Queries.DiRegistrationsAsync(service: "DiscountPolicy", ct: _ct));

    [Fact]
    public async Task DiRegistrations_NotAType()
    {
        var result = await fixture.Queries.DiRegistrationsAsync(service: "OrderService.PlaceAsync", ct: _ct);
        Assert.Contains("is not a type", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiIndex_ResolvesClosedGenericThroughOpenRegistration()
    {
        var view = await fixture.ViewAsync();
        var index = await DiIndex.GetAsync(view, _ct);
        var auditHandler = (await CallThread.Core.Symbols.SymbolResolver.ResolveAsync(view, "OrderPlacedAuditHandler", _ct)).Matches.Single();
        var ctorParam = ((Microsoft.CodeAnalysis.INamedTypeSymbol)auditHandler).InstanceConstructors[0].Parameters[0].Type;
        var resolved = Assert.Single(index.Resolve((Microsoft.CodeAnalysis.INamedTypeSymbol)ctorParam));
        Assert.Equal("InMemoryRepository<AuditEntry>", CallThread.Core.Symbols.SymbolText.TypeName(resolved.Implementation!));
        Assert.Equal("Singleton", resolved.Lifetime);
        Assert.Same(index, await DiIndex.GetAsync(view, _ct));
    }

    [Fact]
    public async Task MessageHandlers_All()
        => Snapshot.Match(await fixture.Queries.MessageHandlersAsync(ct: _ct));

    [Fact]
    public async Task MessageHandlers_ByHandlerType()
        => Snapshot.Match(await fixture.Queries.MessageHandlersAsync("OrderPlacedAuditHandler", ct: _ct));

    [Fact]
    public async Task MessageHandlers_DispatchHelperFindsSendAndPublish()
    {
        var view = await fixture.ViewAsync();
        var index = await MessageHandlerIndex.GetAsync(view, _ct);
        Assert.Equal(
            ["notification INotification", "notification OrderPlaced", "request IdentifiedCommand", "request IdentifiedCommand", "request PlaceOrderCommand", "request T"],
            index.Dispatches.Select(d => $"{d.Kind} {d.Message.Name}").Order(StringComparer.Ordinal));
    }
}
