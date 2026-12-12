using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class DiagnosticsQueryTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task CleanSolution_ErrorsOnly()
        => Assert.Equal("No errors in 6 projects.", await fixture.Queries.DiagnosticsAsync(severity: "error", ct: _ct));

    [Fact]
    public async Task CleanSolution_Warnings()
        => Snapshot.Match(await fixture.Queries.DiagnosticsAsync(ct: _ct));

    [Fact]
    public async Task UnknownProject_ListsProjects()
        => Snapshot.Match(await fixture.Queries.DiagnosticsAsync(project: "Shop.Web", ct: _ct));

    [Fact]
    public async Task UnknownSeverity_Explains()
        => Assert.StartsWith("Unknown severity 'fatal'", await fixture.Queries.DiagnosticsAsync(severity: "fatal", ct: _ct), StringComparison.Ordinal);

    [Fact]
    public async Task BrokenCode_ReportsErrorsAndWarnings()
    {
        await using var shop = await TempSampleShop.CreateAsync(ct: _ct);
        await File.WriteAllTextAsync(shop.PathOf("src/Shop.Application/Broken.cs"), """
            namespace Shop.Application;

            public sealed class Broken
            {
                public int Total() => missingValue + 1;

                public void Unused()
                {
                    int neverRead = 5;
                }

                public string Name() => 42;
            }
            """, _ct);

        var all = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.DiagnosticsAsync(ct: _ct),
            o => o.Contains("CS0103", StringComparison.Ordinal));
        Snapshot.Match(all, "all");

        Snapshot.Match(await shop.Queries.DiagnosticsAsync(file: "Broken.cs", severity: "error", ct: _ct), "file-errors");
        Snapshot.Match(await shop.Queries.DiagnosticsAsync(project: "Shop.Application", limit: 1, ct: _ct), "limit");

        // Fixing the file clears the errors.
        File.Delete(shop.PathOf("src/Shop.Application/Broken.cs"));
        var clean = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.DiagnosticsAsync(severity: "error", ct: _ct),
            o => o.StartsWith("No errors", StringComparison.Ordinal));
        Assert.Equal("No errors in 6 projects.", clean);
    }
}
