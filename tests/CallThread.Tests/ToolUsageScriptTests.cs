using System.Diagnostics;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// Runs scripts/tool-usage.py over the synthetic transcripts in TestData/transcripts.
/// Skips when python3 is not installed, and on Windows.
/// </summary>
public sealed class ToolUsageScriptTests
{
    private static readonly string Script = Path.Combine(SampleShopFixture.RepoRoot, "scripts", "tool-usage.py");
    private static readonly string Transcripts = Path.Combine(SampleShopFixture.RepoRoot, "tests", "CallThread.Tests", "TestData", "transcripts");

    [Fact]
    public void CountsCallThreadAndCSharpTextCalls_ForOneProject()
    {
        var output = Run("--root", Transcripts, "--project", "/work/shop", "--last", "0");

        Assert.Contains("Totals over 2 session(s)", output, StringComparison.Ordinal);
        // Main transcript plus its subagent: find_references twice, trace_flow once.
        Assert.Contains("callthread:   3  find_references 2, trace_flow 1", output, StringComparison.Ordinal);
        // Grep type=cs, Read .cs, rg --type cs (subagent), Glob **/*.cs, cat x.cs, find -name '*.cs' | xargs grep.
        Assert.Contains("C# via text:   6", output, StringComparison.Ordinal);
        Assert.Contains("Bash grep .cs 2", output, StringComparison.Ordinal);
        Assert.Contains("Bash read .cs 1", output, StringComparison.Ordinal);
        Assert.Contains("share via callthread: 33%", output, StringComparison.Ordinal);
        // appsettings.json reads, *.json greps and dotnet build are not C# lookups; /work/other is filtered out.
        Assert.DoesNotContain("callers", output, StringComparison.Ordinal);
    }

    [Fact]
    public void LastLimitsSessions()
    {
        var output = Run("--root", Transcripts, "--last", "1");
        Assert.Contains("Totals over 1 session(s)", output, StringComparison.Ordinal);
    }

    private static string Run(params string[] args)
    {
        // The fixture uses POSIX paths for the sessions' working folders.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The transcript fixture uses POSIX paths.");
        var start = new ProcessStartInfo("python3", [Script, .. args])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("python3 is not installed.");
            throw;
        }

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(30_000), "tool-usage.py timed out");
            Assert.True(process.ExitCode == 0, $"tool-usage.py failed: {stderr}");
            return stdout;
        }
    }
}
