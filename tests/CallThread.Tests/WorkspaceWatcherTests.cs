using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>Answers must follow edits on disk without restarting the server.</summary>
public sealed class WorkspaceWatcherTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task EditedFile_IsReflectedInAnswers()
    {
        await using var shop = await TempSampleShop.CreateAsync(ct: _ct);
        // Bind everything first so document text is already in memory (otherwise Roslyn would
        // lazily read the edited file from disk and the test wouldn't exercise the watcher).
        await shop.Queries.DiagnosticsAsync(ct: _ct);
        var before = shop.Host.Version;
        var path = shop.PathOf("src/Shop.Domain/Orders/IOrderValidator.cs");
        var text = await File.ReadAllTextAsync(path, _ct);
        await File.WriteAllTextAsync(path, text.Replace(
            "public IReadOnlyList<string> Validate(OrderRequest request)",
            "public bool IsValid(OrderRequest request) => Validate(request).Count == 0;\n\n    public IReadOnlyList<string> Validate(OrderRequest request)",
            StringComparison.Ordinal), _ct);

        var output = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.DescribeSymbolAsync("OrderValidator.IsValid", ct: _ct),
            o => o.StartsWith("public bool IsValid", StringComparison.Ordinal));

        Assert.StartsWith("public bool IsValid(OrderRequest request)", output, StringComparison.Ordinal);
        Assert.True(shop.Host.Version > before);
        var status = await shop.Queries.WorkspaceStatusAsync(_ct);
        Assert.Contains("file watching on · last refresh", status, StringComparison.Ordinal);
        Assert.Contains("(1 edited file)", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewFile_IsAddedToOwningProject()
    {
        await using var shop = await TempSampleShop.CreateAsync(ct: _ct);
        Directory.CreateDirectory(shop.PathOf("src/Shop.Domain/Orders/Refunds"));
        await File.WriteAllTextAsync(shop.PathOf("src/Shop.Domain/Orders/Refunds/Refund.cs"),
            "namespace Shop.Domain.Orders.Refunds;\n\npublic sealed class Refund(Order order)\n{\n    public Order Order { get; } = order;\n}\n", _ct);

        var output = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.DescribeSymbolAsync("Refund", ct: _ct),
            o => o.Contains("in Shop.Domain", StringComparison.Ordinal));
        Assert.Contains("in Shop.Domain · src/Shop.Domain/Orders/Refunds/Refund.cs:3", output, StringComparison.Ordinal);

        // The new type binds against the project's other types (Order resolved, no errors).
        var diagnostics = await shop.Queries.DiagnosticsAsync(file: "Refunds/Refund.cs", severity: "error", ct: _ct);
        Assert.Equal("No errors in src/Shop.Domain/Orders/Refunds/Refund.cs.", diagnostics);
    }

    [Fact]
    public async Task DeletedFile_IsRemoved()
    {
        await using var shop = await TempSampleShop.CreateAsync(ct: _ct);
        File.Delete(shop.PathOf("src/Shop.Infrastructure/HttpInventoryClient.cs"));

        var output = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.FindImplementationsAsync("IInventoryClient", _ct),
            o => !o.Contains("HttpInventoryClient", StringComparison.Ordinal));
        Assert.DoesNotContain("HttpInventoryClient", output, StringComparison.Ordinal);
        Assert.Contains("AlwaysInStock", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenamedFolder_IsPickedUpByRescan()
    {
        await using var shop = await TempSampleShop.CreateAsync(ct: _ct);
        Directory.Move(shop.PathOf("src/Shop.Domain/Pricing"), shop.PathOf("src/Shop.Domain/Discounts"));

        var output = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.DescribeSymbolAsync("DiscountPolicy", members: "none", ct: _ct),
            o => o.Contains("src/Shop.Domain/Discounts/DiscountPolicy.cs", StringComparison.Ordinal));
        Assert.Contains("src/Shop.Domain/Discounts/DiscountPolicy.cs", output, StringComparison.Ordinal);

        var symbols = await shop.Queries.FindSymbolAsync("DiscountPolicy", kind: "class", ct: _ct);
        Assert.DoesNotContain("/Pricing/", symbols, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectFileChange_ReEvaluatesSolution()
    {
        await using var shop = await TempSampleShop.CreateAsync(ct: _ct);
        var csproj = shop.PathOf("src/Shop.Domain/Shop.Domain.csproj");
        await File.WriteAllTextAsync(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <DefineConstants>$(DefineConstants);REFUNDS</DefineConstants>
              </PropertyGroup>
            </Project>
            """, _ct);

        var status = await TempSampleShop.EventuallyAsync(
            () => shop.Queries.WorkspaceStatusAsync(_ct),
            o => o.Contains("project files changed; solution re-evaluated", StringComparison.Ordinal),
            TimeSpan.FromSeconds(60));
        Assert.True(status.Contains("project files changed; solution re-evaluated", StringComparison.Ordinal), status);

        // Only MSBuild re-evaluation can surface the new compilation symbol.
        var solution = await shop.Host.GetSolutionAsync(_ct);
        var domain = solution.Projects.Single(p => p.Name == "Shop.Domain");
        Assert.Contains("REFUNDS", domain.ParseOptions!.PreprocessorSymbolNames);
    }

    [Fact]
    public async Task WatchingOff_IgnoresNewFiles()
    {
        await using var shop = await TempSampleShop.CreateAsync(watch: false, ct: _ct);
        await File.WriteAllTextAsync(shop.PathOf("src/Shop.Domain/Orders/Refund.cs"),
            "namespace Shop.Domain.Orders;\n\npublic sealed class Refund;\n", _ct);
        await Task.Delay(1500, _ct);

        Assert.StartsWith("No symbol named 'Refund'", await shop.Queries.DescribeSymbolAsync("Refund", ct: _ct), StringComparison.Ordinal);
        Assert.Contains("file watching off", await shop.Queries.WorkspaceStatusAsync(_ct), StringComparison.Ordinal);
        Assert.Equal(1, shop.Host.Version);
    }
}
