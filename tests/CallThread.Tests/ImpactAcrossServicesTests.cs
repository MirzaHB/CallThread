using System.Diagnostics;
using CallThread.Core.Impact;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>change_impact follows a change in one service back to the page in another that ends up running it.</summary>
public sealed class ImpactAcrossServicesTests : IAsyncLifetime
{
    private const string Page = "src/Web/Components/Buy.razor";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "callthread-impact-" + Guid.NewGuid().ToString("N")[..8]);
    private WorkspaceHost _host = null!;
    private CodeQueries _queries = null!;

    public async ValueTask InitializeAsync()
    {
        var source = Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures-boundaries", "Http");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj")) continue;
            Write(relative, await File.ReadAllTextAsync(file, _ct));
        }

        Write(Page, """
            @page "/buy"
            @inject OrdersClient Orders

            <h1>Buy</h1>
            <button @onclick="BuyAsync">Buy now</button>

            @code {
                private async Task BuyAsync()
                {
                    await Orders.CreateAsync();
                }
            }

            """);
        Write("src/Web/Components/_Imports.razor", "@using Microsoft.AspNetCore.Components.Web\n");
        Write(".gitignore", "bin/\nobj/\n");
        await RunAsync("git", "init -q -b main");
        await RunAsync("git", "add -A");
        await RunAsync("git", "-c user.name=Test -c user.email=test@example.com commit -q -m initial");
        await RunAsync("dotnet", "restore Http.slnx --verbosity quiet");
        _host = new WorkspaceHost(new WorkspaceOptions { SolutionPath = Path.Combine(_dir, "Http.slnx"), LoadWaitTimeout = TimeSpan.FromMinutes(5), WatchFiles = false });
        await _host.GetSolutionAsync(_ct);
        _queries = new CodeQueries(_host);
    }

    public ValueTask DisposeAsync()
    {
        _host?.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Git's read-only objects on Windows; a leftover temp folder is harmless.
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ChangeInTheApi_ReachesThePageThatCallsItOverHttp()
    {
        Replace("src/Orders.Api/OrdersApi.cs", "    public void Save()\n    {\n", "    public void Save()\n    {\n        _ = 1;\n");
        var result = await _queries.ChangeImpactAsync(new ChangeImpactRequest { Depth = 6 }, _ct);
        var impact = result.Impact!;

        var call = Assert.Single(impact.Edges, e => e.Kind == "http_calls");
        Assert.Equal("medium", call.Confidence);
        Assert.Equal("endpoint:POST /api/orders", call.To);
        Assert.Equal("OrdersClient.CreateAsync", Node(call.From).Name);

        var page = Assert.Single(impact.Nodes, n => n.Kind == "frontend");
        Assert.Equal("Buy.razor", page.Name);
        Assert.Equal(["page /buy"], page.Tags!);
        Assert.Equal(new ImpactLocation(Page, 1), page.Location! with { EndLine = null });
        Assert.Contains(impact.Edges, e => e.From == page.Id && Node(e.To).Name == "Buy.BuyAsync");
        Assert.Equal(2, impact.Summary.AffectedEntryPoints);
        Assert.Null(impact.Warnings);
        Assert.Contains("← POST /api/orders, Buy.razor [page /buy]", result.Text, StringComparison.Ordinal);

        ImpactNode Node(string id) => impact.Nodes.Single(n => n.Id == id);
    }

    [Fact]
    public async Task RazorChanges_BelongToTheComponentOrItsMembers()
    {
        Replace(Page, "<h1>Buy</h1>", "<h1>Buy</h1>\n<p>Free returns</p>");
        Replace(Page, "        await Orders.CreateAsync();", "        await Orders.CreateAsync();\n        await Task.Yield();");
        var impact = (await _queries.ChangeImpactAsync(new ChangeImpactRequest(), _ct)).Impact!;

        Assert.Null(impact.Unmapped);
        Assert.Equal(
            [("Buy.BuyAsync", new ImpactChange("modified", 1, 0)), ("Buy.razor", new ImpactChange("modified", 1, 0))],
            impact.Nodes.Where(n => n.Change is not null).OrderBy(n => n.Name, StringComparer.Ordinal).Select(n => (n.Name, n.Change!)));
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
    }

    private void Replace(string relative, string find, string replace)
    {
        var text = File.ReadAllText(Path.Combine(_dir, relative));
        Assert.Contains(find, text, StringComparison.Ordinal);
        Write(relative, text.Replace(find, replace, StringComparison.Ordinal));
    }

    private async Task RunAsync(string file, string args)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args) { WorkingDirectory = _dir, RedirectStandardError = true })!;
        var error = await process.StandardError.ReadToEndAsync(_ct);
        await process.WaitForExitAsync(_ct);
        Assert.True(process.ExitCode == 0, $"{file} {args}: {error}");
    }
}
