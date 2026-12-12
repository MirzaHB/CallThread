using System.Diagnostics;
using System.Text.Json;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// Runs plugin/hooks/csharp-nudge.sh (the Claude Code PreToolUse hook) with sample payloads.
/// The hook needs a POSIX sh, so these tests skip on Windows.
/// </summary>
public sealed class PluginHookTests : IDisposable
{
    private static readonly string Script = Path.Combine(SampleShopFixture.RepoRoot, "plugin", "hooks", "csharp-nudge.sh");

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "rs-hook-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
    }

    [Theory]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Grep","tool_input":{"pattern":"PlaceAsync","type":"cs"}}""")]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Grep","tool_input":{"pattern":"x","glob":"**/*.cs"}}""")]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Glob","tool_input":{"pattern":"src/**/*.cs"}}""")]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Bash","tool_input":{"command":"rg -n \"PlaceAsync\" --type cs src"}}""")]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Bash","tool_input":{"command":"grep -rn \"IOrderService\" --include=*.cs ."}}""")]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Bash","tool_input":{"command":"find . -name \"*.cs\" | xargs grep Order"}}""")]
    public void CSharpSearch_AddsSearchContext(string payload)
    {
        SkipOnWindows();
        var context = AssertContext(Run(payload));
        Assert.Contains("find_references", context, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"session_id":"s","tool_name":"Read","tool_input":{"file_path":"/repo/src/Orders/OrderService.cs"}}""")]
    [InlineData("""{"session_id":"s","tool_name":"Bash","tool_input":{"command":"cat src/Orders/OrderService.cs"}}""")]
    public void CSharpRead_AddsReadContext(string payload)
    {
        SkipOnWindows();
        var context = AssertContext(Run(payload));
        Assert.Contains("get_source", context, StringComparison.Ordinal);
    }

    [Fact]
    public void IdentifierGrep_InCSharpRepo_AddsContext()
    {
        SkipOnWindows();
        var cwd = JsonSerializer.Serialize(SampleShopFixture.SolutionDirectory);
        AssertContext(Run($$$"""{"session_id":"s","cwd":{{{cwd}}},"tool_name":"Grep","tool_input":{"pattern":"OrderService"}}"""));
    }

    [Theory]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Grep","tool_input":{"pattern":"OrderService"}}""")]
    [InlineData("""{"session_id":"s","cwd":"/tmp","tool_name":"Grep","tool_input":{"pattern":"color","glob":"*.css"}}""")]
    [InlineData("""{"session_id":"s","tool_name":"Read","tool_input":{"file_path":"/repo/README.md"}}""")]
    [InlineData("""{"session_id":"s","tool_name":"Bash","tool_input":{"command":"dotnet build src/Shop.Api/Shop.Api.csproj"}}""")]
    [InlineData("""{"session_id":"s","tool_name":"Bash","tool_input":{"command":"git diff src/Orders/OrderService.cs"}}""")]
    [InlineData("""{"session_id":"s","tool_name":"Edit","tool_input":{"file_path":"/repo/src/Orders/OrderService.cs"}}""")]
    [InlineData("not json at all")]
    [InlineData("")]
    public void OtherCalls_PrintNothing(string payload)
    {
        SkipOnWindows();
        var (exit, stdout) = Run(payload);
        Assert.Equal(0, exit);
        Assert.Equal("", stdout.Trim());
    }

    [Fact]
    public void NudgesAtMostTwicePerSession()
    {
        SkipOnWindows();
        const string Payload = """{"session_id":"abc-123","tool_name":"Grep","tool_input":{"pattern":"x","type":"cs"}}""";
        AssertContext(Run(Payload));
        AssertContext(Run(Payload));
        Assert.Equal("", Run(Payload).Stdout.Trim());

        // A different session starts over.
        AssertContext(Run(Payload.Replace("abc-123", "def-456", StringComparison.Ordinal)));
    }

    [Fact]
    public void DisabledByEnvironmentVariable()
    {
        SkipOnWindows();
        var (exit, stdout) = Run("""{"session_id":"s","tool_name":"Grep","tool_input":{"pattern":"x","type":"cs"}}""",
            ("CALLTHREAD_NUDGE", "0"));
        Assert.Equal(0, exit);
        Assert.Equal("", stdout.Trim());
    }

    private static string AssertContext((int Exit, string Stdout) result)
    {
        Assert.Equal(0, result.Exit);
        using var doc = JsonDocument.Parse(result.Stdout);
        var root = doc.RootElement;
        Assert.Single(root.EnumerateObject());
        var output = root.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", output.GetProperty("hookEventName").GetString());
        // Non-blocking: never allow/deny/ask, never rewrite the tool input.
        Assert.False(output.TryGetProperty("permissionDecision", out _));
        Assert.False(output.TryGetProperty("updatedInput", out _));
        var context = output.GetProperty("additionalContext").GetString();
        Assert.False(string.IsNullOrWhiteSpace(context));
        Assert.StartsWith("CallThread tip:", context, StringComparison.Ordinal);
        return context!;
    }

    private (int Exit, string Stdout) Run(string payload, params (string Name, string Value)[] env)
    {
        var start = new ProcessStartInfo("sh", [Script])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["CLAUDE_PLUGIN_DATA"] = _dataDir;
        start.Environment.Remove("CALLTHREAD_NUDGE");
        start.Environment.Remove("CALLTHREAD_NUDGE_MAX");
        foreach (var (name, value) in env) start.Environment[name] = value;

        using var process = Process.Start(start)!;
        try
        {
            process.StandardInput.Write(payload);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The hook may exit before reading its input (e.g. when disabled); that's fine.
        }
        var stdout = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(10_000), "hook timed out");
        return (process.ExitCode, stdout);
    }

    private static void SkipOnWindows() =>
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The hook is a POSIX sh script.");
}
