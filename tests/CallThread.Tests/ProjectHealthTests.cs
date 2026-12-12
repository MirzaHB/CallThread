using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>An unrestored solution must not produce silent empty answers (benchmarks/FINDINGS.md #1).</summary>
public sealed class ProjectHealthTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task UnrestoredSolution_WarnsInAnswersAndStatus()
    {
        await using var shop = await TempSampleShop.CreateAsync(watch: false, restore: false, _ct);

        var refs = await shop.Queries.FindReferencesAsync("OrderService.PlaceAsync", ct: _ct);
        Assert.StartsWith("⚠ 6 of 6 projects have unresolved references", refs, StringComparison.Ordinal);
        Assert.Contains("run `dotnet restore`", refs, StringComparison.Ordinal);

        var callees = await shop.Queries.CalleesAsync("OrderService.PlaceAsync", ct: _ct);
        Assert.StartsWith("⚠ ", callees, StringComparison.Ordinal);

        var status = await shop.Queries.WorkspaceStatusAsync(_ct);
        Assert.Contains("6 projects have unresolved package references", status, StringComparison.Ordinal);
        Assert.Contains("Shop.Api: not restored (no obj/project.assets.json)", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestoreWhileRunning_ClearsTheWarning()
    {
        await using var shop = await TempSampleShop.CreateAsync(watch: true, restore: false, _ct);
        Assert.StartsWith("⚠ ", await shop.Queries.FindReferencesAsync("OrderService.PlaceAsync", ct: _ct), StringComparison.Ordinal);

        await TempSampleShop.RestoreAsync(shop.Directory, _ct);
        var refs = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.FindReferencesAsync("OrderService.PlaceAsync", ct: _ct),
            r => !r.StartsWith('⚠'),
            TimeSpan.FromSeconds(60));
        Assert.DoesNotContain("⚠", refs, StringComparison.Ordinal);
        Assert.Contains("OrdersController.Create", refs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestoredSolution_HasNoWarning()
    {
        var refs = await fixture.Queries.FindReferencesAsync("OrderService.PlaceAsync", ct: _ct);
        Assert.DoesNotContain("⚠", refs, StringComparison.Ordinal);
        Assert.DoesNotContain("unresolved package references", await fixture.Queries.WorkspaceStatusAsync(_ct), StringComparison.Ordinal);
    }
}
