using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

public sealed class SolutionLocatorTests
{
    private static readonly string Expected = Path.Combine(SampleShopFixture.SolutionDirectory, "SampleShop.slnx");

    [Fact]
    public void ExplicitFile_IsUsed()
        => Assert.Equal(Expected, SolutionLocator.Locate(Expected, "/").Path);

    [Fact]
    public void ExplicitFolder_FindsSolutionInIt()
        => Assert.Equal(Expected, SolutionLocator.Locate(SampleShopFixture.SolutionDirectory, "/").Path);

    [Fact]
    public void ExplicitFolder_FindsSolutionOneLevelDown()
        => Assert.Equal(Expected, SolutionLocator.Locate(Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures"), "/").Path);

    [Fact]
    public void StartDirectory_WalksUpToSolution()
    {
        var projectDir = Path.Combine(SampleShopFixture.SolutionDirectory, "src", "Shop.Api");
        Assert.Equal(Expected, SolutionLocator.Locate(null, projectDir).Path);
    }

    [Fact]
    public void MissingPath_ReportsError()
    {
        var (path, error) = SolutionLocator.Locate("/definitely/not/here.sln", "/");
        Assert.Null(path);
        Assert.Contains("does not exist", error, StringComparison.Ordinal);
    }
}
