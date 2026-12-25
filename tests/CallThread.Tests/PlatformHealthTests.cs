using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Symbols;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// Projects that fail for platform or workload reasons get the right advice, not "run dotnet restore"
/// (WPF projects on macOS, MAUI projects without the workload).
/// </summary>
/// <remarks>The fixture lives outside tests/fixtures so solution discovery there still finds only SampleShop.</remarks>
public sealed class PlatformHealthTests
{
    private static readonly string FixtureDirectory = Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures-platform", "PlatformMix");

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task WindowsProject_LoadsOffWindows_AndWorkloadProjectIsReportedAsSkipped()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows-only projects load normally on Windows.");
        var dir = CopyFixture();
        try
        {
            // Restore what can be restored, with Windows targeting on.
            await RunAsync("dotnet", "restore src/Desktop/Desktop.csproj -p:EnableWindowsTargeting=true --verbosity quiet", dir);
            var queries = await LoadAsync(dir);

            // Few projects affected: the skip note comes once per snapshot, on the first answer.
            var form = await queries.DescribeSymbolAsync("MainForm", ct: _ct);
            Assert.StartsWith("⚠ 1 project skipped (needs the android workload: Mobile); answers don't cover it. (shown once)", form, StringComparison.Ordinal);
            Assert.DoesNotContain("dotnet restore", form, StringComparison.Ordinal);
            Assert.Contains("base chain: Form → ContainerControl", form, StringComparison.Ordinal);

            var status = await queries.WorkspaceStatusAsync(_ct);
            Assert.DoesNotContain("unresolved", status, StringComparison.Ordinal);
            Assert.Contains("1 project skipped (platform or workload", status, StringComparison.Ordinal);
            Assert.Contains("Mobile: needs the android workload; restore can't fix it until the workload is installed", status, StringComparison.Ordinal);
            Assert.DoesNotContain("Desktop:", status, StringComparison.Ordinal);
        }
        finally
        {
            Delete(dir);
        }
    }

    [Fact]
    public async Task UnrestoredWindowsProject_AdvisesWindowsTargeting_NotPlainRestore()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows-only projects load normally on Windows.");
        var dir = CopyFixture();
        try
        {
            var queries = await LoadAsync(dir);
            var status = await queries.WorkspaceStatusAsync(_ct);
            Assert.Contains("Core: not restored (no obj/project.assets.json)", status, StringComparison.Ordinal);
            Assert.Contains("Desktop: Windows-only project; not restored; restore with `dotnet restore -p:EnableWindowsTargeting=true`", status, StringComparison.Ordinal);
            Assert.Contains("Mobile: needs the android workload", status, StringComparison.Ordinal);

            var refs = await queries.FindReferencesAsync("Greeter.Hello", ct: _ct);
            Assert.StartsWith("⚠ 1 of 3 projects have unresolved references (Core); run `dotnet restore`.", refs, StringComparison.Ordinal);
            Assert.Contains("⚠ 2 projects skipped (Windows-only on this OS: Desktop; needs the android workload: Mobile)", refs, StringComparison.Ordinal);
            // Skipped projects aren't analysed, so say whether their files mention the symbol at all.
            Assert.Contains("Skipped projects (Desktop, Mobile) are not analysed; 2 files mention Greeter and Hello by name: ", refs, StringComparison.Ordinal);
            Assert.Contains("src/Desktop/MainForm.cs:7", refs, StringComparison.Ordinal);
        }
        finally
        {
            Delete(dir);
        }
    }

    [Theory]
    [InlineData("Failure: Msbuild failed when processing the file 'src/App/App.csproj' with message: To build a project targeting Windows on this operating system, set the EnableWindowsTargeting property to true.",
        ProjectProblemKind.WindowsOnly, "Windows-only project; not restored for Windows targeting")]
    [InlineData("Failure: Msbuild failed when processing the file 'src/ClientApp/ClientApp.csproj' with message: error NETSDK1147: To build this project, the following workloads must be installed: maui-android maui-ios",
        ProjectProblemKind.MissingWorkload, "needs the maui-android maui-ios workload")]
    public void LoadMessages_AreClassified(string message, ProjectProblemKind kind, string reason)
    {
        var problem = ProjectHealth.Classify(message);
        Assert.NotNull(problem);
        Assert.Equal(kind, problem.Kind);
        Assert.Equal(reason, problem.Reason);
        Assert.True(problem.IsSkip);
    }

    [Fact]
    public void OtherMessages_AreNotClassified()
        => Assert.Null(ProjectHealth.Classify("Failure: Msbuild failed when processing the file 'a.csproj' with message: The SDK 'Foo' could not be found."));

    private async Task<CodeQueries> LoadAsync(string dir)
    {
        var host = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(dir, "PlatformMix.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = false,
        });
        await host.GetSolutionAsync(_ct);
        return new CodeQueries(host);
    }

    private static string CopyFixture()
    {
        var dir = Path.Combine(Path.GetTempPath(), "callthread-platform-" + Guid.NewGuid().ToString("N")[..8]);
        Copy(FixtureDirectory, dir);
        return dir;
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

    private static void Delete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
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
