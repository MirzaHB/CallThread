using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// Output shape fixes from benchmarks/FINDINGS.md: direct generic implementations, compact
/// listings, fair truncation of wide results, and answering for a few ambiguous matches at once.
/// </summary>
public sealed class CompactOutputTests(SampleShopFixture fixture) : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private WorkspaceHost _smallHost = null!;
    private CodeQueries _small = null!;

    public async ValueTask InitializeAsync()
    {
        // Same read-only fixture, but with a tiny output budget so results must be cut.
        _smallHost = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(SampleShopFixture.SolutionDirectory, "SampleShop.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = false,
            MaxOutputChars = 700,
        });
        _small = new CodeQueries(_smallHost);
        await _smallHost.GetSolutionAsync(_ct);
    }

    public ValueTask DisposeAsync()
    {
        _smallHost.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Implementations_GenericInterfaceInOtherProjectIsDirect()
    {
        var result = await fixture.Queries.FindImplementationsAsync("INotificationHandler", _ct);
        Assert.DoesNotContain("indirect", result, StringComparison.Ordinal);
        Snapshot.Match(result);
    }

    [Fact]
    public async Task References_Compact()
        => Snapshot.Match(await fixture.Queries.FindReferencesAsync("Order", compact: true, ct: _ct));

    [Fact]
    public async Task References_OverBudget_SummarisesEveryProjectFirst()
    {
        var result = await _small.FindReferencesAsync("Order", ct: _ct);
        Assert.Contains("By project: ", result, StringComparison.Ordinal);
        Assert.Contains("Details cut for: ", result, StringComparison.Ordinal);
        Assert.DoesNotContain("omitted (output budget)", result, StringComparison.Ordinal);
        Snapshot.Match(result);
    }

    [Fact]
    public async Task Callers_OverBudget_SaysHowManyDirectCallers()
    {
        var result = await _small.CallersAsync("OrderService.PlaceAsync", depth: 4, includeTests: true, ct: _ct);
        Snapshot.Match(result);
    }

    [Fact]
    public async Task AmbiguousName_WithTwoOrThreeMatches_AnswersForEach()
    {
        var result = await fixture.Queries.FindImplementationsAsync("Describe", _ct);
        Assert.StartsWith("'Describe' matches 3 symbols; answering for each:", result, StringComparison.Ordinal);
        Snapshot.Match(result);
    }

    [Fact]
    public async Task WideHierarchy_IsGroupedByFolder()
    {
        await using var shop = await TempSampleShop.CreateAsync(watch: true, _ct);
        var classes = string.Join("\n", Enumerable.Range(1, 13).Select(i =>
            $"public sealed class Promo{i:00}Discount : PercentageDiscount {{ public Promo{i:00}Discount() : base({i}) {{ }} }}"));
        var dir = shop.PathOf("src/Shop.Domain/Pricing/Promotions");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "Promotions.cs"), $"namespace Shop.Domain.Pricing.Promotions;\n\n{classes}\n", _ct);

        var result = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.TypeHierarchyAsync("DiscountPolicy", "down", _ct),
            r => r.Contains("Promo13Discount", StringComparison.Ordinal),
            TimeSpan.FromSeconds(30));
        Assert.Contains("by folder", result, StringComparison.Ordinal);
        Snapshot.Match(result);
    }
}
