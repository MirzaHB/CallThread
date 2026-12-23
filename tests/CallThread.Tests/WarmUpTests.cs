using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>Compiling ahead of the first question must not change any answer.</summary>
public sealed class WarmUpTests
{
    [Fact]
    public async Task WarmUp_LeavesAnswersUnchanged_AndRunsAlongsideQueries()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var shop = await TempSampleShop.CreateAsync(watch: false, ct: ct);
        var warming = shop.Queries.WarmUpAsync(ct);
        var during = await shop.Queries.FindReferencesAsync("OrderService.PlaceAsync", ct: ct);
        await warming;
        await shop.Queries.WarmUpAsync(ct);

        Assert.Contains("OrdersController.Create", during, StringComparison.Ordinal);
        Assert.Equal(during, await shop.Queries.FindReferencesAsync("OrderService.PlaceAsync", ct: ct));
    }
}
