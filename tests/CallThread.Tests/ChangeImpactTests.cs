using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using CallThread.Core.Impact;
using CallThread.Tests.Infrastructure;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CallThread.Tests;

/// <summary>
/// A temp copy of SampleShop turned into a git repository with one commit. Tests edit the working
/// tree and reset it first, so they run one at a time within the class.
/// </summary>
public sealed class ImpactRepoFixture : IAsyncLifetime
{
    public TempSampleShop Shop { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Shop = await TempSampleShop.CreateAsync(watch: false);
        await File.WriteAllTextAsync(Shop.PathOf(".gitignore"), "bin/\nobj/\n.callthread/\n");
        await GitAsync("init", "-q", "-b", "main");
        await GitAsync("add", "-A");
        await GitAsync("-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-q", "-m", "initial");
    }

    public async ValueTask DisposeAsync() => await Shop.DisposeAsync();

    /// <summary>Back to the initial commit on main: no edits, no untracked files, no extra branches.</summary>
    public async Task ResetAsync()
    {
        await GitAsync("checkout", "-q", "-f", "main");
        await GitAsync("reset", "-q", "--hard", "HEAD");
        await GitAsync("clean", "-q", "-fd");
        var branches = await GitAsync("branch", "--format=%(refname:short)");
        foreach (var branch in branches.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(b => b != "main"))
            await GitAsync("branch", "-q", "-D", branch);
    }

    public async Task<string> GitAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = Shop.Directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {await stderr}");
        return await stdout;
    }

    public async Task EditAsync(string relativePath, string find, string replace)
    {
        var path = Shop.PathOf(relativePath);
        var text = await File.ReadAllTextAsync(path);
        Assert.Contains(find, text, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, text.Replace(find, replace, StringComparison.Ordinal));
    }
}

public sealed class ChangeImpactTests(ImpactRepoFixture repo) : IClassFixture<ImpactRepoFixture>
{
    private const string PlaceAsyncImpl = "M:Shop.Application.OrderService.PlaceAsync(Shop.Domain.Orders.OrderRequest,System.Threading.CancellationToken)";
    private const string PlaceAsyncInterface = "M:Shop.Application.IOrderService.PlaceAsync(Shop.Domain.Orders.OrderRequest,System.Threading.CancellationToken)";
    private const string OrderServicePath = "src/Shop.Application/OrderService.cs";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task HandlerBehindAGenericWrapper_ReachesOnlyItsOwnEndpoint()
    {
        await repo.ResetAsync();
        await repo.EditAsync("src/Shop.Application/Returns/ReturnCommands.cs", "        request.Approve();", "        request.Approve();\n        _ = request.Id;");
        var impact = (await RunAsync()).Impact!;

        // Both endpoints send IdentifiedCommand<T, bool>; only one of them wraps this handler's command.
        var endpoint = Assert.Single(impact.Nodes, n => n.Kind == "endpoint");
        Assert.Contains("approve", endpoint.Name, StringComparison.OrdinalIgnoreCase);
    }

    private Task<ChangeImpactResult> RunAsync(ChangeImpactRequest? request = null)
        => repo.Shop.Queries.ChangeImpactAsync(request ?? new ChangeImpactRequest(), _ct);

    private async Task<(ChangeImpactResult Result, JsonElement Json)> RunJsonAsync(ChangeImpactRequest? request = null)
    {
        var result = await RunAsync(request);
        Assert.False(result.IsError, result.Text);
        var json = JsonDocument.Parse(result.Impact!.ToJson()).RootElement.Clone();
        ContractRules.Validate(json);
        return (result, json);
    }

    private Task InsertInPlaceAsync()
        => repo.EditAsync(OrderServicePath,
            "        var errors = validator.Validate(request);",
            "        ArgumentNullException.ThrowIfNull(request);\n        var errors = validator.Validate(request);");

    [Fact]
    public async Task NoChanges_ReturnsEmptyGraph()
    {
        await repo.ResetAsync();
        var (result, json) = await RunJsonAsync();
        Assert.Equal(0, json.GetProperty("nodes").GetArrayLength());
        Assert.Equal(0, json.GetProperty("edges").GetArrayLength());
        Assert.Equal(0, json.GetProperty("summary").GetProperty("changedSymbols").GetInt32());
        Assert.Equal("HEAD", json.GetProperty("base").GetProperty("ref").GetString());
        Assert.Contains("No C# symbols changed.", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MethodBodyEdit_ReachesEndpointsHandlerAndHostedService()
    {
        await repo.ResetAsync();
        await InsertInPlaceAsync();
        var (result, json) = await RunJsonAsync();
        var nodes = Nodes(json);

        var changed = nodes[PlaceAsyncImpl];
        Assert.Equal("method", changed.GetProperty("kind").GetString());
        Assert.Equal(0, changed.GetProperty("distance").GetInt32());
        var change = changed.GetProperty("change");
        Assert.Equal("modified", change.GetProperty("type").GetString());
        Assert.Equal(1, change.GetProperty("linesAdded").GetInt32());
        Assert.Equal(0, change.GetProperty("linesRemoved").GetInt32());
        Assert.False(change.TryGetProperty("signatureChanged", out _));
        Assert.Equal(OrderServicePath, changed.GetProperty("location").GetProperty("path").GetString());

        // Interface member + DI wiring.
        Assert.Contains(Edge(json, PlaceAsyncImpl, PlaceAsyncInterface, "implements"), Edges(json));
        Assert.Contains(Edges(json), e => e.From == PlaceAsyncInterface && e.To == PlaceAsyncImpl && e.Kind == "di_resolves");

        // HTTP endpoints, the message handler and the hosted service that sends it.
        var endpoint = nodes["endpoint:POST /api/orders"];
        Assert.Equal("endpoint", endpoint.GetProperty("kind").GetString());
        Assert.Equal("POST", endpoint.GetProperty("endpoint").GetProperty("method").GetString());
        Assert.Contains(Edges(json), e => e.From == "endpoint:POST /api/orders" && e.Kind == "routes_to"
            && e.To.StartsWith("M:Shop.Api.Controllers.OrdersController.Create(", StringComparison.Ordinal));
        Assert.True(nodes.ContainsKey("endpoint:POST /api/quick-buy"));
        Assert.Equal("handler", nodes["M:Shop.Application.Orders.PlaceOrderHandler.Handle(Shop.Application.Orders.PlaceOrderCommand,System.Threading.CancellationToken)"].GetProperty("kind").GetString());
        var job = nodes["M:Shop.Api.RecurringOrderJob.ExecuteAsync(System.Threading.CancellationToken)"];
        Assert.Equal("hostedService", job.GetProperty("kind").GetString());
        Assert.Contains("hosted-service", job.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));

        // Callees one hop down, with the DI-chosen implementation.
        Assert.Contains(Edges(json), e => e.From == PlaceAsyncImpl && e.Kind == "calls"
            && e.To.StartsWith("M:Shop.Application.IInventoryClient.ReserveAsync(", StringComparison.Ordinal));
        Assert.Contains(Edges(json), e => e.Kind == "di_resolves"
            && e.From.StartsWith("M:Shop.Application.IInventoryClient.ReserveAsync(", StringComparison.Ordinal)
            && e.To.StartsWith("M:Shop.Infrastructure.HttpInventoryClient.ReserveAsync(", StringComparison.Ordinal));

        Snapshot.Match(StableText(result.Text));
    }

    [Fact]
    public async Task EntityPropertySignatureChange_TagsPublicApiAndMigration()
    {
        await repo.ResetAsync();
        await repo.EditAsync("src/Shop.Domain/Orders/Order.cs", "public string? DiscountCode { get; set; }", "public string DiscountCode { get; set; } = \"\";");
        var (result, json) = await RunJsonAsync();
        var nodes = Nodes(json);

        var prop = nodes["P:Shop.Domain.Orders.Order.DiscountCode"];
        Assert.Equal("property", prop.GetProperty("kind").GetString());
        Assert.True(prop.GetProperty("change").GetProperty("signatureChanged").GetBoolean());
        var tags = prop.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray();
        Assert.Contains("public-api", tags);
        Assert.Contains("migration?", tags);

        Assert.Equal("entity", nodes["entity:Shop.Domain.Orders.Order"].GetProperty("kind").GetString());
        Assert.Contains(Edge(json, "P:Shop.Domain.Orders.Order.DiscountCode", "entity:Shop.Domain.Orders.Order", "uses_entity"), Edges(json));
        Assert.Contains(Edges(json), e => e.From == PlaceAsyncImpl && e.To == "P:Shop.Domain.Orders.Order.DiscountCode" && e.Kind == "calls");
        Assert.True(json.GetProperty("summary").GetProperty("entities").GetInt32() >= 1);
        Snapshot.Match(StableText(result.Text));
    }

    [Fact]
    public async Task AddedAndRemovedMembers_AreReported()
    {
        await repo.ResetAsync();
        await repo.EditAsync("src/Shop.Domain/Orders/Order.Status.cs",
            "    public void Cancel(string reason) => Status = OrderStatus.Cancelled;\n", "");
        await repo.EditAsync(OrderServicePath,
            "    public Task<Order?> GetAsync(",
            "    public int Count() => 0;\n\n    public Task<Order?> GetAsync(");
        var (result, json) = await RunJsonAsync();
        var nodes = Nodes(json);

        var removed = nodes["M:Shop.Domain.Orders.Order.Cancel(System.String)"];
        Assert.Equal("removed", removed.GetProperty("change").GetProperty("type").GetString());
        Assert.Equal(1, removed.GetProperty("change").GetProperty("linesRemoved").GetInt32());
        Assert.Equal("src/Shop.Domain/Orders/Order.Status.cs", removed.GetProperty("location").GetProperty("path").GetString());
        Assert.Contains("public-api", removed.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));

        var added = nodes["M:Shop.Application.OrderService.Count"];
        Assert.Equal("added", added.GetProperty("change").GetProperty("type").GetString());
        Assert.Equal(1, added.GetProperty("change").GetProperty("linesAdded").GetInt32());
        Assert.Equal(2, json.GetProperty("summary").GetProperty("changedSymbols").GetInt32());
        Snapshot.Match(StableText(result.Text));
    }

    [Fact]
    public async Task ParameterChange_IsOneSignatureChange()
    {
        await repo.ResetAsync();
        await repo.EditAsync("src/Shop.Domain/Orders/Order.Status.cs", "public void Cancel(string reason)", "public void Cancel(string reason, bool notify)");
        var (_, json) = await RunJsonAsync();
        var changed = Nodes(json).Values.Where(n => n.TryGetProperty("change", out _)).ToList();
        var node = Assert.Single(changed);
        Assert.Equal("M:Shop.Domain.Orders.Order.Cancel(System.String,System.Boolean)", node.GetProperty("id").GetString());
        Assert.Equal("modified", node.GetProperty("change").GetProperty("type").GetString());
        Assert.True(node.GetProperty("change").GetProperty("signatureChanged").GetBoolean());
    }

    [Fact]
    public async Task NonCSharpFiles_AreUnmapped()
    {
        await repo.ResetAsync();
        await File.WriteAllTextAsync(repo.Shop.PathOf("src/Shop.Api/appsettings.json"), "{ \"Logging\": {} }\n", _ct);
        await repo.EditAsync(OrderServicePath, "using MediatR;", "using MediatR; // messaging");
        var (_, json) = await RunJsonAsync();
        Assert.Equal(0, json.GetProperty("nodes").GetArrayLength());
        var unmapped = json.GetProperty("unmapped").EnumerateArray()
            .Select(u => (u.GetProperty("path").GetString(), u.GetProperty("reason").GetString())).ToList();
        Assert.Contains(("src/Shop.Api/appsettings.json", "not a C# file"), unmapped);
        Assert.Contains(unmapped, u => u.Item1 == OrderServicePath && u.Item2!.StartsWith("no member or type changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProvidedChanges_AreUsedInsteadOfGit()
    {
        await repo.ResetAsync();
        // Working tree is clean; the caller says lines 17-18 (inside OrderValidator.Validate) changed.
        var (_, json) = await RunJsonAsync(new ChangeImpactRequest
        {
            Changes = [new FileChange { Path = "src/Shop.Domain/Orders/IOrderValidator.cs", Status = "modified", Hunks = [new DiffHunk(17, 1, 17, 2)] }],
        });
        var changed = Nodes(json).Values.Where(n => n.TryGetProperty("change", out _)).Select(n => n.GetProperty("id").GetString()).ToList();
        Assert.Equal(["M:Shop.Domain.Orders.OrderValidator.Validate(Shop.Domain.Orders.OrderRequest)"], changed);
    }

    [Fact]
    public async Task StagedScope_OnlyIncludesTheIndex()
    {
        await repo.ResetAsync();
        await InsertInPlaceAsync();
        await repo.GitAsync("add", OrderServicePath);
        await repo.EditAsync("src/Shop.Domain/Orders/Order.Status.cs", "public void MarkPlaced()", "public void MarkPlaced( )");

        var (_, staged) = await RunJsonAsync(new ChangeImpactRequest { Scope = "staged" });
        Assert.Equal("staged", staged.GetProperty("scope").GetString());
        var stagedChanged = ChangedIds(staged);
        Assert.Contains(PlaceAsyncImpl, stagedChanged);
        Assert.DoesNotContain("M:Shop.Domain.Orders.Order.MarkPlaced", stagedChanged);

        var (_, working) = await RunJsonAsync(new ChangeImpactRequest { Scope = "working" });
        Assert.Contains("M:Shop.Domain.Orders.Order.MarkPlaced", ChangedIds(working));
    }

    [Fact]
    public async Task BranchScope_ComparesWithMergeBase()
    {
        await repo.ResetAsync();
        await repo.GitAsync("checkout", "-q", "-b", "feature");
        await InsertInPlaceAsync();
        await repo.GitAsync("-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-q", "-am", "feature work");

        var (_, json) = await RunJsonAsync(new ChangeImpactRequest { Scope = "branch", Base = "main" });
        Assert.Equal("branch", json.GetProperty("scope").GetString());
        Assert.Equal("main", json.GetProperty("base").GetProperty("ref").GetString());
        Assert.Contains(PlaceAsyncImpl, ChangedIds(json));

        // The same commit is not a working-tree change.
        var (_, working) = await RunJsonAsync();
        Assert.Empty(ChangedIds(working));
    }

    [Fact]
    public async Task MaxNodes_TruncatesFarthestFirst()
    {
        await repo.ResetAsync();
        await InsertInPlaceAsync();
        var (_, json) = await RunJsonAsync(new ChangeImpactRequest { MaxNodes = 3 });
        Assert.Equal(3, json.GetProperty("nodes").GetArrayLength());
        Assert.True(json.GetProperty("truncated").GetBoolean());
        Assert.Contains("raise maxNodes", json.GetProperty("truncationHint").GetString(), StringComparison.Ordinal);
        Assert.Contains(PlaceAsyncImpl, ChangedIds(json));
    }

    [Fact]
    public async Task MaxNodes_BelowChangedCount_KeepsEveryChangedSymbol()
    {
        await repo.ResetAsync();
        await InsertInPlaceAsync();
        await repo.EditAsync(OrderServicePath,
            "    public Task<Order?> GetAsync(",
            "    public int Count() => 0;\n\n    public Task<Order?> GetAsync(");
        var (_, full) = await RunJsonAsync();
        Assert.True(full.GetProperty("nodes").GetArrayLength() > 2);

        var (result, json) = await RunJsonAsync(new ChangeImpactRequest { MaxNodes = 1 });
        Assert.False(result.IsError, result.Text);
        Assert.Equal(2, ChangedIds(json).Count);
        Assert.Equal(2, json.GetProperty("nodes").GetArrayLength());
        Assert.True(json.GetProperty("truncated").GetBoolean());

        // Only changed nodes, more of them than the budget.
        var (onlyChanged, changedJson) = await RunJsonAsync(new ChangeImpactRequest { Depth = 0, CalleeDepth = 0, MaxNodes = 1 });
        Assert.False(onlyChanged.IsError, onlyChanged.Text);
        Assert.Equal(2, changedJson.GetProperty("nodes").GetArrayLength());
    }

    [Fact]
    public async Task UnknownScope_IsAnError()
    {
        var result = await RunAsync(new ChangeImpactRequest { Scope = "yesterday" });
        Assert.True(result.IsError);
        Assert.Contains("Unknown scope", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_JsonFormat_ReturnsStructuredContentAndText()
    {
        await repo.ResetAsync();
        await InsertInPlaceAsync();

        await using var client = await McpClient.CreateAsync(
            new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "callthread",
                Command = "dotnet",
                Arguments = [ServerDllPath(), "--solution", Path.Combine(repo.Shop.Directory, "SampleShop.slnx"), "--no-index", "--no-watch"],
                WorkingDirectory = repo.Shop.Directory,
                EnvironmentVariables = new Dictionary<string, string?> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" },
            }),
            cancellationToken: _ct);

        CallToolResult result;
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            result = await client.CallToolAsync("change_impact", new Dictionary<string, object?> { ["format"] = "json" }, cancellationToken: _ct);
            var text = result.Content.OfType<TextContentBlock>().Single().Text;
            if (result.IsError != true || !text.StartsWith("Still loading", StringComparison.Ordinal) || DateTime.UtcNow > deadline) break;
            await Task.Delay(500, _ct);
        }

        Assert.NotEqual(true, result.IsError);
        var textJson = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement;
        Assert.NotNull(result.StructuredContent);
        var structured = JsonSerializer.SerializeToElement(result.StructuredContent);
        ContractRules.Validate(structured);
        Assert.Equal(textJson.GetRawText(), structured.GetRawText());
        Assert.Contains(PlaceAsyncImpl, ChangedIds(structured));

        // Default text format, and the changes argument binding.
        var text2 = await client.CallToolAsync("change_impact", new Dictionary<string, object?>
        {
            ["changes"] = new[] { new { path = "src/Shop.Domain/Orders/IOrderValidator.cs", status = "modified", hunks = new[] { new { oldStart = 17, oldLines = 1, newStart = 17, newLines = 2 } } } },
        }, cancellationToken: _ct);
        Assert.NotEqual(true, text2.IsError);
        Assert.Contains("OrderValidator.Validate", text2.Content.OfType<TextContentBlock>().Single().Text, StringComparison.Ordinal);
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static Dictionary<string, JsonElement> Nodes(JsonElement json)
        => json.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!, StringComparer.Ordinal);

    private static List<(string From, string To, string Kind)> Edges(JsonElement json)
        => json.GetProperty("edges").EnumerateArray()
            .Select(e => (e.GetProperty("from").GetString()!, e.GetProperty("to").GetString()!, e.GetProperty("kind").GetString()!))
            .ToList();

    private static (string, string, string) Edge(JsonElement json, string from, string to, string kind)
    {
        _ = json;
        return (from, to, kind);
    }

    private static List<string> ChangedIds(JsonElement json)
        => json.GetProperty("nodes").EnumerateArray()
            .Where(n => n.TryGetProperty("change", out _))
            .Select(n => n.GetProperty("id").GetString()!)
            .ToList();

    /// <summary>Commit hashes differ per run.</summary>
    private static string StableText(string text) => Regex.Replace(text, @"\(([0-9a-f]{7})\)", "(<commit>)");

    private static string ServerDllPath()
    {
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = tfmDir.Parent!.Name;
        var serverBuild = Path.Combine(SampleShopFixture.RepoRoot, "src", "CallThread.Server", "bin", configuration, tfmDir.Name, "callthread.dll");
        return File.Exists(serverBuild) ? serverBuild : Path.Combine(AppContext.BaseDirectory, "callthread.dll");
    }
}

/// <summary>
/// The rules of the VS Code extension's validator (vscode/src/contract.ts, parseChangeImpact) plus
/// the contract's "rules the extension relies on", ported to assertions.
/// </summary>
internal static class ContractRules
{
    private static readonly HashSet<string?> NodeKinds =
        ["type", "method", "constructor", "property", "field", "event", "endpoint", "handler", "hostedService", "entity", "frontend", "external"];

    private static readonly HashSet<string?> EdgeKinds =
        ["calls", "implements", "overrides", "di_resolves", "routes_to", "handles", "uses_entity", "references_type", "http_calls"];

    private static readonly HashSet<string?> Scopes = ["working", "staged", "branch"];
    private static readonly HashSet<string?> ChangeTypes = ["added", "modified", "removed"];
    private static readonly HashSet<string?> Confidences = ["exact", "high", "medium"];

    public static void Validate(JsonElement root)
    {
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        NoNulls(root, "$");
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(Path.IsPathRooted(root.GetProperty("solutionRoot").GetString()), "solutionRoot must be absolute");
        Assert.Contains(root.GetProperty("scope").GetString(), Scopes);
        if (root.TryGetProperty("base", out var b))
        {
            Assert.Equal(JsonValueKind.String, b.GetProperty("ref").ValueKind);
            Assert.Equal(JsonValueKind.String, b.GetProperty("commit").ValueKind);
        }

        var ids = new HashSet<string?>(StringComparer.Ordinal);
        var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
        foreach (var n in nodes)
        {
            var id = n.GetProperty("id").GetString()!;
            Assert.True(ids.Add(id), $"duplicate node id {id}");
            Assert.Contains(n.GetProperty("kind").GetString(), NodeKinds);
            Assert.Equal(JsonValueKind.String, n.GetProperty("name").ValueKind);
            OptionalString(n, "signature");
            OptionalString(n, "project");
            if (n.TryGetProperty("location", out var loc)) Location(loc, allowEnd: true);
            if (n.TryGetProperty("change", out var c))
            {
                Assert.Contains(c.GetProperty("type").GetString(), ChangeTypes);
                Assert.True(c.GetProperty("linesAdded").GetInt32() >= 0);
                Assert.True(c.GetProperty("linesRemoved").GetInt32() >= 0);
                if (c.TryGetProperty("signatureChanged", out var s)) Assert.Equal(JsonValueKind.True, s.ValueKind);
            }

            if (n.TryGetProperty("endpoint", out var ep))
            {
                Assert.Equal(JsonValueKind.String, ep.GetProperty("method").ValueKind);
                Assert.Equal(JsonValueKind.String, ep.GetProperty("route").ValueKind);
            }

            if (n.TryGetProperty("distance", out var d)) Assert.True(d.GetInt32() >= 0);
            if (n.TryGetProperty("tags", out var tags))
                Assert.All(tags.EnumerateArray(), t => Assert.Equal(JsonValueKind.String, t.ValueKind));
        }

        foreach (var e in root.GetProperty("edges").EnumerateArray())
        {
            Assert.Contains(e.GetProperty("kind").GetString(), EdgeKinds);
            Assert.Contains(e.GetProperty("from").GetString(), ids);
            Assert.Contains(e.GetProperty("to").GetString(), ids);
            if (e.TryGetProperty("confidence", out var conf)) Assert.Contains(conf.GetString(), Confidences);
            if (e.TryGetProperty("location", out var loc)) Location(loc, allowEnd: false);
        }

        var summary = root.GetProperty("summary");
        Assert.Equal(nodes.Count(n => n.TryGetProperty("change", out _)), summary.GetProperty("changedSymbols").GetInt32());
        Assert.Equal(nodes.Count(n => n.GetProperty("kind").GetString() is "endpoint" or "handler" or "hostedService" or "frontend"),
            summary.GetProperty("affectedEntryPoints").GetInt32());
        Assert.Equal(nodes.Count(n => n.GetProperty("kind").GetString() == "entity"), summary.GetProperty("entities").GetInt32());

        if (root.TryGetProperty("unmapped", out var unmapped))
        {
            foreach (var u in unmapped.EnumerateArray())
            {
                RelativePath(u.GetProperty("path").GetString()!);
                Assert.Equal(JsonValueKind.String, u.GetProperty("reason").ValueKind);
            }
        }

        if (root.TryGetProperty("truncated", out var tr)) Assert.Equal(JsonValueKind.True, tr.ValueKind);
        OptionalString(root, "truncationHint");
        if (root.TryGetProperty("warnings", out var w))
            Assert.All(w.EnumerateArray(), x => Assert.Equal(JsonValueKind.String, x.ValueKind));
    }

    private static void Location(JsonElement loc, bool allowEnd)
    {
        RelativePath(loc.GetProperty("path").GetString()!);
        var line = loc.GetProperty("line").GetInt32();
        Assert.True(line >= 1, "lines are 1-based");
        if (loc.TryGetProperty("endLine", out var end))
        {
            Assert.True(allowEnd, "edge locations have no endLine");
            Assert.True(end.GetInt32() >= line);
        }
    }

    private static void RelativePath(string path)
    {
        Assert.False(Path.IsPathRooted(path), $"path must be relative: {path}");
        Assert.DoesNotContain('\\', path);
    }

    private static void OptionalString(JsonElement o, string key)
    {
        if (o.TryGetProperty(key, out var v)) Assert.Equal(JsonValueKind.String, v.ValueKind);
    }

    private static void NoNulls(JsonElement e, string path)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Null:
                Assert.Fail($"{path} is null; optional fields must be omitted");
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject()) NoNulls(p.Value, path + "." + p.Name);
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in e.EnumerateArray()) NoNulls(item, $"{path}[{i++}]");
                break;
        }
    }
}
