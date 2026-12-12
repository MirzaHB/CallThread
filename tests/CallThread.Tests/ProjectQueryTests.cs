using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class ProjectQueryTests(SampleShopFixture fixture)
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProjectGraph_ListsProjectsInDependencyOrder()
        => Snapshot.Match(await fixture.Queries.ProjectGraphAsync(includePackages: false, _ct));

    [Fact]
    public async Task WorkspaceStatus_ReportsReady()
    {
        var status = await fixture.Queries.WorkspaceStatusAsync(_ct);
        Assert.Contains("State: ready · 6 projects", status, StringComparison.Ordinal);
    }
}
