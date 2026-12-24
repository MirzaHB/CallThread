using CallThread.Tests.Infrastructure;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CallThread.Tests;

/// <summary>
/// Runs the real server process over stdio, the same way Claude Code does, and talks to it with
/// the official MCP client. Catches problems unit tests can't: stdout pollution, tool
/// registration, argument binding and annotations.
/// </summary>
public sealed class McpEndToEndTests(SampleShopFixture fixture)
{
    /// <summary>~3,000 tokens. Measured 8.7k chars after trimming (was 17.2k).</summary>
    private const int ToolListBudgetChars = 5_500;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Server_ListsReadOnlyTools_AndAnswersProjectGraph()
    {
        // The shared fixture has already restored SampleShop, which the server needs to load it.
        Assert.NotNull(fixture.Host);

        await using var client = await McpClient.CreateAsync(
            new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "callthread",
                Command = "dotnet",
                // --no-index: never write .callthread/ into the shared fixture folder.
                Arguments = [ServerDllPath(), "--solution", Path.Combine(SampleShopFixture.SolutionDirectory, "SampleShop.slnx"), "--no-index"],
                WorkingDirectory = SampleShopFixture.SolutionDirectory,
                EnvironmentVariables = new Dictionary<string, string?> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" },
            }),
            cancellationToken: _ct);

        var tools = await client.ListToolsAsync(cancellationToken: _ct);
        var names = tools.Select(t => t.Name).ToArray();
        // The rest are callable (project_graph and workspace_status below) but not listed.
        Assert.Equal(["callers", "find_references", "find_symbol", "get_source", "trace_flow"], names.Order(StringComparer.Ordinal));
        Assert.All(tools, t =>
        {
            Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint, $"{t.Name} must be annotated read-only");
            Assert.False(string.IsNullOrWhiteSpace(t.Description), $"{t.Name} needs a description");
        });

        // Listed tools load upfront in Claude Code (no ToolSearch round trip on first use).
        Assert.All(tools, t =>
        {
            var flag = t.ProtocolTool.Meta?["anthropic/alwaysLoad"]?.GetValue<bool>() ?? false;
            Assert.True(flag, $"{t.Name}: anthropic/alwaysLoad is {flag}");
        });

        // Tool definitions and instructions sit in the model's context for the whole session.
        // Keep them small: detailed "which tool when" guidance belongs in the plugin skill.
        var definitionChars = (client.ServerInstructions?.Length ?? 0) + tools.Sum(t =>
            t.Name.Length + (t.Description?.Length ?? 0) + t.ProtocolTool.InputSchema.GetRawText().Length);
        Assert.True(definitionChars <= ToolListBudgetChars,
            $"Tool list is {definitionChars} chars (~{definitionChars / 3.5:F0} tokens), over the {ToolListBudgetChars}-char budget. Shorten descriptions.");

        await WaitUntilReadyAsync(client);

        var graph = await CallTextAsync(client, "project_graph");
        Assert.Contains("Shop.Api", graph, StringComparison.Ordinal);
        Assert.Contains("→ Shop.Domain", graph, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("all", 19)]
    [InlineData("core,endpoints", 6)]
    public async Task ToolsOption_ChoosesWhatIsListed(string tools, int expected)
    {
        await using var client = await McpClient.CreateAsync(
            new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "callthread",
                Command = "dotnet",
                Arguments = [ServerDllPath(), "--solution", Path.Combine(SampleShopFixture.SolutionDirectory, "SampleShop.slnx"), "--no-index", "--tools", tools],
                WorkingDirectory = SampleShopFixture.SolutionDirectory,
            }),
            cancellationToken: _ct);
        var listed = await client.ListToolsAsync(cancellationToken: _ct);
        Assert.Equal(expected, listed.Count);
        Assert.Contains(listed, t => t.Name == "endpoints");
    }

    private async Task WaitUntilReadyAsync(McpClient client)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        string status;
        do
        {
            status = await CallTextAsync(client, "workspace_status");
            if (status.Contains("State: ready", StringComparison.Ordinal)) return;
            Assert.DoesNotContain("State: failed", status, StringComparison.Ordinal);
            await Task.Delay(500, _ct);
        }
        while (DateTime.UtcNow < deadline);

        Assert.Fail("Server did not finish loading SampleShop in time. Last status:\n" + status);
    }

    private async Task<string> CallTextAsync(McpClient client, string tool, Dictionary<string, object?>? args = null)
    {
        var result = await client.CallToolAsync(tool, args ?? [], cancellationToken: _ct);
        Assert.NotEqual(true, result.IsError);
        return string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
    }

    /// <summary>The server's own build output (same configuration as the tests), falling back to the copy next to the tests.</summary>
    private static string ServerDllPath()
    {
        // AppContext.BaseDirectory = tests/CallThread.Tests/bin/<Configuration>/<tfm>/
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = tfmDir.Parent!.Name;
        var serverBuild = Path.Combine(SampleShopFixture.RepoRoot, "src", "CallThread.Server", "bin", configuration, tfmDir.Name, "callthread.dll");
        if (File.Exists(serverBuild))
            return serverBuild;

        var local = Path.Combine(AppContext.BaseDirectory, "callthread.dll");
        Assert.True(File.Exists(local), $"Server build output not found at {serverBuild} or {local}");
        return local;
    }
}
