using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// trace_flow follows an HttpClient call to the endpoint that serves it (field test: eShop's
/// WebApp → Ordering.API hop ended at "[HTTP out] HttpClient.SendAsync").
/// </summary>
/// <remarks>The fixture lives outside tests/fixtures so solution discovery there still finds only SampleShop.</remarks>
public sealed class HttpBoundaryTests
{
    private static readonly string FixtureDirectory = Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures-boundaries", "Http");

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task HttpCalls_AreLinkedToTheirEndpoints()
    {
        var dir = Path.Combine(Path.GetTempPath(), "callthread-http-" + Guid.NewGuid().ToString("N")[..8]);
        Copy(FixtureDirectory, dir);
        try
        {
            await RunAsync("dotnet", "restore Http.slnx --verbosity quiet", dir);
            var host = new WorkspaceHost(new WorkspaceOptions
            {
                SolutionPath = Path.Combine(dir, "Http.slnx"),
                LoadWaitTimeout = TimeSpan.FromMinutes(5),
                WatchFiles = false,
            });
            await host.GetSolutionAsync(_ct);
            var queries = new CodeQueries(host);

            // Field + HttpRequestMessage + SendAsync; the typed client's base address names the
            // Aspire resource "orders-api", so Other.Api's identical route is not offered.
            var create = await queries.TraceFlowAsync("OrdersClient.CreateAsync", ct: _ct);
            Assert.Contains("[HTTP] POST /api/orders/ (service 'orders-api' = Orders.Api) ⇒ Orders.Api: OrdersApi.CreateOrder (POST /api/orders)", create, StringComparison.Ordinal);
            Assert.Contains("OrderStore.Save", create, StringComparison.Ordinal);
            Assert.DoesNotContain("OtherOrders", create, StringComparison.Ordinal);

            // Constant + interpolation hole → route parameter; controller route.
            var item = await queries.TraceFlowAsync("OrdersClient.GetItemAsync", ct: _ct);
            Assert.Contains("[HTTP] GET /api/items/{id}", item, StringComparison.Ordinal);
            Assert.Contains("Orders.Api: ItemsController.Get (GET /api/items/{id})", item, StringComparison.Ordinal);

            // Concatenation with a query string: the literal route wins over the {id} template.
            var by = await queries.TraceFlowAsync("OrdersClient.GetByAsync", ct: _ct);
            Assert.Contains("ItemsController.GetBy (GET /api/items/by)", by, StringComparison.Ordinal);
            Assert.DoesNotContain("ItemsController.Get (", by, StringComparison.Ordinal);

            // No endpoint in the solution: the call stays an outgoing HTTP call.
            var unknown = await queries.TraceFlowAsync("OrdersClient.DeleteUnknownAsync", ct: _ct);
            Assert.Contains("[HTTP out] DELETE /api/nothing", unknown, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var sub in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(sub);
            if (name is "bin" or "obj" or ".callthread") continue;
            Copy(sub, Path.Combine(target, name));
        }
    }

    private async Task RunAsync(string file, string args, string cwd)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync(_ct);
        var stderr = process.StandardError.ReadToEndAsync(_ct);
        await process.WaitForExitAsync(_ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{file} {args} failed:\n{await stdout}\n{await stderr}");
    }
}
