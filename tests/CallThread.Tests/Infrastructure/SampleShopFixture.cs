using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;

[assembly: AssemblyFixture(typeof(CallThread.Tests.Infrastructure.SampleShopFixture))]

namespace CallThread.Tests.Infrastructure;

/// <summary>
/// Restores and loads tests/fixtures/SampleShop once for the whole test run. All query tests
/// share it, so loading cost (MSBuild evaluation) is paid once.
/// </summary>
public sealed class SampleShopFixture : IAsyncLifetime
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static string SolutionDirectory { get; } = Path.Combine(RepoRoot, "tests", "fixtures", "SampleShop");

    public WorkspaceHost Host { get; private set; } = null!;

    public CodeQueries Queries { get; private set; } = null!;

    /// <summary>A view over the loaded solution, for tests that use the indexes directly.</summary>
    public async Task<CallThread.Core.Symbols.SolutionView> ViewAsync()
        => new(await Host.GetSolutionAsync(), Host.RootDirectory);

    public async ValueTask InitializeAsync()
    {
        await RunAsync("dotnet", "restore SampleShop.slnx --verbosity quiet", SolutionDirectory);
        Host = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = Path.Combine(SolutionDirectory, "SampleShop.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
        });
        Queries = new CodeQueries(Host);
        await Host.GetSolutionAsync();
    }

    public ValueTask DisposeAsync()
    {
        Host.Dispose();
        return ValueTask.CompletedTask;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CallThread.slnx")))
                return dir.FullName;
        }

        throw new InvalidOperationException("Could not find CallThread.slnx above the test output folder.");
    }

    private static async Task RunAsync(string file, string args, string cwd)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{file} {args} failed:\n{await stdout}\n{await stderr}");
    }
}
