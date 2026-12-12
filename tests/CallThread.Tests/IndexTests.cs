using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Data.Sqlite;
using CallThread.Core.Queries;
using CallThread.Core.Symbols;
using CallThread.Core.Workspace;
using CallThread.Index;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>One restored temp copy of SampleShop shared by the index tests (never the shared fixture folder).</summary>
public sealed class IndexTestFixture : IAsyncLifetime
{
    public TempSampleShop Shop { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Shop = await TempSampleShop.CreateAsync(watch: false);

    public ValueTask DisposeAsync() => Shop.DisposeAsync();
}

public sealed class IndexTests(IndexTestFixture fixture) : IClassFixture<IndexTestFixture>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private TempSampleShop Shop => fixture.Shop;

    /// <summary>Each test gets its own database file inside the temp copy.</summary>
    private IndexStore NewStore() => new(Path.Combine(Shop.Directory, ".callthread-test", Guid.NewGuid().ToString("N")[..8] + ".db"));

    private async Task<SolutionView> ViewAsync() => new(await Shop.Host.GetSolutionAsync(_ct), Shop.Host.RootDirectory);

    [Fact]
    public async Task Build_IndexesSymbolsAndRelationships()
    {
        var store = NewStore();
        var result = await new IndexBuilder(store).BuildAsync(await ViewAsync(), _ct);

        Assert.True(result.FilesIndexed >= 15, $"indexed {result.FilesIndexed}");
        Assert.Equal(0, result.FilesUnchanged);

        using var db = Open(store);
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM edge_list WHERE kind = 'calls' AND from_id LIKE 'M:Shop.Api.Controllers.OrdersController.Create(%' AND to_id LIKE 'M:Shop.Application.IOrderService.PlaceAsync(%'"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM edge_list WHERE kind = 'implements' AND from_id = 'T:Shop.Application.OrderService' AND to_id = 'T:Shop.Application.IOrderService'"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM edge_list WHERE kind = 'implements' AND from_id LIKE 'M:Shop.Application.OrderService.PlaceAsync(%' AND to_id LIKE 'M:Shop.Application.IOrderService.PlaceAsync(%'"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM edge_list WHERE kind = 'inherits' AND from_id = 'T:Shop.Domain.Pricing.LoyaltyDiscount' AND to_id = 'T:Shop.Domain.Pricing.PercentageDiscount'"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM edge_list WHERE kind = 'overrides' AND from_id LIKE 'M:Shop.Domain.Pricing.PercentageDiscount.Apply(%' AND to_id LIKE 'M:Shop.Domain.Pricing.DiscountPolicy.Apply(%'"));
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM edge_list WHERE kind = 'references_type' AND from_id LIKE 'M:Shop.Application.IOrderService.PlaceAsync(%' AND to_id = 'T:Shop.Domain.Orders.Order'"));
        // Partial class: one row per declaring file.
        Assert.Equal(2, Count(db, "SELECT COUNT(*) FROM symbol_list WHERE id = 'T:Shop.Domain.Orders.Order'"));
        // Primary constructor is indexed; generated files (obj/) are not.
        Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM symbol_list WHERE kind = 'ctor' AND id LIKE 'M:Shop.Application.OrderService.#ctor(%'"));
        Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM files WHERE path LIKE '%/obj/%'"));
        Assert.Equal(6, Count(db, "SELECT COUNT(*) FROM projects"));
    }

    [Fact]
    public async Task Build_IsIncremental()
    {
        var store = NewStore();
        var builder = new IndexBuilder(store);
        var view = await ViewAsync();
        var first = await builder.BuildAsync(view, _ct);

        var again = await builder.BuildAsync(view, _ct);
        Assert.Equal(0, again.FilesIndexed);
        Assert.Equal(first.FilesIndexed, again.FilesUnchanged);

        // Edit one file in memory: only that file is re-indexed, and the new member appears.
        var solution = view.Solution;
        var docId = solution.Projects.SelectMany(p => p.Documents).First(d => d.FilePath!.EndsWith("IOrderValidator.cs", StringComparison.Ordinal)).Id;
        var text = await solution.GetDocument(docId)!.GetTextAsync(_ct);
        var edited = solution.WithDocumentText(docId, SourceText.From(text + "\npublic static class ValidatorExtras { public static bool IsStrict() => true; }\n"));
        var afterEdit = await builder.BuildAsync(new SolutionView(edited, view.RootDirectory), _ct);
        Assert.Equal(1, afterEdit.FilesIndexed);
        using (var db = Open(store))
            Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM symbol_list WHERE id = 'M:Shop.Domain.Orders.ValidatorExtras.IsStrict'"));

        // Remove the file: its rows go away.
        var removed = edited.RemoveDocument(docId);
        var afterRemove = await builder.BuildAsync(new SolutionView(removed, view.RootDirectory), _ct);
        Assert.Equal(1, afterRemove.FilesRemoved);
        using (var db = Open(store))
        {
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM symbol_list WHERE id LIKE 'T:Shop.Domain.Orders.%Validator%' OR id LIKE 'M:Shop.Domain.Orders.ValidatorExtras.%'"));
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM edge_list WHERE file LIKE '%IOrderValidator.cs'"));
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM names WHERE id LIKE '%ValidatorExtras%'"));
        }
    }

    [Fact]
    public async Task Build_RebuildsWhenSchemaOrToolVersionDiffers()
    {
        var store = NewStore();
        var builder = new IndexBuilder(store);
        var view = await ViewAsync();
        var first = await builder.BuildAsync(view, _ct);

        using (var db = Open(store, readOnly: false))
            Exec(db, "PRAGMA user_version = 999;");
        Assert.Equal(first.FilesIndexed, (await builder.BuildAsync(view, _ct)).FilesIndexed);

        using (var db = Open(store, readOnly: false))
            Exec(db, "UPDATE meta SET value = 'some-older-build' WHERE key = 'tool_version';");
        Assert.Null(new IndexReader(store).BuiltAt); // stale index is never trusted for reads
        Assert.Equal(first.FilesIndexed, (await builder.BuildAsync(view, _ct)).FilesIndexed);
    }

    [Fact]
    public async Task DefaultLocation_GetsItsOwnGitignore()
    {
        var store = new IndexStore(IndexOptions.DefaultPath(Shop.Directory));
        await new IndexBuilder(store).BuildAsync(await ViewAsync(), _ct);

        var ignore = Path.Combine(Shop.Directory, ".callthread", ".gitignore");
        Assert.True(File.Exists(store.Path));
        Assert.Contains("*", await File.ReadAllLinesAsync(ignore, _ct));
    }

    [Fact]
    public async Task ColdStart_AnswersFromIndexWhileLoading_ThenFromLiveWorkspace()
    {
        var store = NewStore();
        await new IndexBuilder(store).BuildAsync(await ViewAsync(), _ct);
        var liveGraph = await Shop.Queries.ProjectGraphAsync(includePackages: false, _ct);

        using var cold = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(Shop.Directory, "SampleShop.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = false,
        });
        var reader = new IndexReader(store);
        var queries = new CodeQueries(cold, reader);

        var found = await queries.FindSymbolAsync("OrderService", ct: _ct);
        Assert.StartsWith("(from index built ", found, StringComparison.Ordinal);
        Assert.Contains("live analysis still loading)", found, StringComparison.Ordinal);
        Assert.Contains("class      T:Shop.Application.OrderService  src/Shop.Application/OrderService.cs:16", found, StringComparison.Ordinal);

        // The cached project graph is the same text the live tool produces, under a one-line header.
        var cachedGraph = await queries.ProjectGraphAsync(includePackages: false, _ct);
        Assert.Equal(liveGraph.Split('\n')[..^1], cachedGraph.Split('\n')[1..^1]);

        await cold.GetSolutionAsync(_ct);
        var live = await queries.FindSymbolAsync("OrderService", ct: _ct);
        Assert.DoesNotContain("from index", live, StringComparison.Ordinal);
        Assert.Contains("Index: ", await queries.WorkspaceStatusAsync(_ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reader_WithoutIndex_FallsThroughToLiveAnswer()
    {
        var reader = new IndexReader(NewStore());
        Assert.Null(reader.BuiltAt);
        Assert.Null(reader.StatusLine());
        var queries = new CodeQueries(Shop.Host, reader);
        Assert.StartsWith("1 match for 'OrderValidator'", await queries.FindSymbolAsync("OrderValidator", kind: "class", ct: _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reader_FiltersByKindProjectAndQualifier()
    {
        var store = NewStore();
        await new IndexBuilder(store).BuildAsync(await ViewAsync(), _ct);
        var reader = new IndexReader(store);

        var methods = await reader.FindSymbolAsync("OrderService.PlaceAsync", "method", null, 20, 6000, _ct);
        Assert.NotNull(methods);
        Assert.Contains("M:Shop.Application.OrderService.PlaceAsync(", methods, StringComparison.Ordinal);
        Assert.DoesNotContain("T:", methods, StringComparison.Ordinal);

        var inApi = await reader.FindSymbolAsync("Order", "type", "Shop.Api", 20, 6000, _ct);
        Assert.NotNull(inApi);
        Assert.Contains("T:Shop.Api.Controllers.OrdersController", inApi, StringComparison.Ordinal);
        Assert.DoesNotContain("T:Shop.Domain", inApi, StringComparison.Ordinal);

        var partial = await reader.FindSymbolAsync("Order", "class", null, 1, 6000, _ct);
        Assert.Contains("T:Shop.Domain.Orders.Order  src/Shop.Domain/Orders/Order.cs:4 (+1 partial)", partial, StringComparison.Ordinal);
    }

    private static SqliteConnection Open(IndexStore store, bool readOnly = true)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store.Path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static long Count(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

/// <summary>The background service: follows workspace snapshots and disables itself when it can't write.</summary>
public sealed class IndexServiceTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Service_FollowsFileEdits()
    {
        await using var shop = await TempSampleShop.CreateAsync(watch: true, _ct);
        var store = new IndexStore(IndexOptions.DefaultPath(shop.Directory));
        using var service = new IndexService(shop.Host, new IndexBuilder(store), new IndexOptions { Debounce = TimeSpan.FromMilliseconds(100) });
        await service.StartAsync(_ct);
        var reader = new IndexReader(store);

        await WaitUntil(() => service.Passes >= 1);
        Assert.True(service.LastResult!.SymbolRows > 50);

        await File.WriteAllTextAsync(shop.PathOf("src/Shop.Domain/Orders/Refund.cs"),
            "namespace Shop.Domain.Orders;\n\npublic sealed class RefundRequest { public decimal Amount { get; init; } }\n", _ct);
        await WaitUntil(() => reader.FindSymbolAsync("RefundRequest", null, null, 5, 6000, _ct).Result is { } r && r.Contains("T:Shop.Domain.Orders.RefundRequest", StringComparison.Ordinal));

        await service.StopAsync(_ct);
        Assert.True(service.Enabled);
    }

    [Fact]
    public async Task Service_DisablesItselfWhenTheIndexCannotBeWritten()
    {
        await using var shop = await TempSampleShop.CreateAsync(watch: false, _ct);
        // A regular file where the index folder should be: creating the directory fails.
        var blocker = Path.Combine(shop.Directory, "not-a-folder");
        await File.WriteAllTextAsync(blocker, "", _ct);
        var store = new IndexStore(Path.Combine(blocker, "index.db"));
        using var service = new IndexService(shop.Host, new IndexBuilder(store), new IndexOptions { Debounce = TimeSpan.FromMilliseconds(10) });
        await service.StartAsync(_ct);

        await WaitUntil(() => !service.Enabled);
        Assert.Equal(0, service.Passes);
        await service.StopAsync(_ct);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Condition not met within 30s.");
            await Task.Delay(100);
        }
    }
}
