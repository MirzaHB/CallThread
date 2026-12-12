using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;

namespace CallThread.Tests.Infrastructure;

/// <summary>
/// A private, restored copy of the SampleShop fixture in a temp folder, for tests that edit files.
/// The shared <see cref="SampleShopFixture"/> must never be modified.
/// </summary>
public sealed class TempSampleShop : IAsyncDisposable
{
    private TempSampleShop(string directory, WorkspaceHost host)
    {
        Directory = directory;
        Host = host;
        Queries = new CodeQueries(host);
    }

    public string Directory { get; }

    public WorkspaceHost Host { get; }

    public CodeQueries Queries { get; }

    public string PathOf(string relative) => System.IO.Path.Combine(Directory, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public static Task<TempSampleShop> CreateAsync(bool watch = true, CancellationToken ct = default)
        => CreateAsync(watch, restore: true, ct);

    /// <summary>Copies (and, unless <paramref name="restore"/> is false, restores) the fixture, then loads it.</summary>
    /// <param name="watch">Watch files for changes.</param>
    /// <param name="restore">False leaves the copy unrestored (no obj/), like a fresh clone.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<TempSampleShop> CreateAsync(bool watch, bool restore, CancellationToken ct)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "callthread-" + Guid.NewGuid().ToString("N")[..8]);
        Copy(SampleShopFixture.SolutionDirectory, dir);
        if (restore) await RestoreAsync(dir, ct);

        var host = new WorkspaceHost(new WorkspaceOptions
        {
            SolutionPath = System.IO.Path.Combine(dir, "SampleShop.slnx"),
            LoadWaitTimeout = TimeSpan.FromMinutes(5),
            WatchFiles = watch,
        });
        await host.GetSolutionAsync(ct);
        return new TempSampleShop(dir, host);
    }

    /// <summary>Polls a query until its output satisfies <paramref name="condition"/>, or returns the last output after the timeout.</summary>
    public static async Task<string> EventuallyAsync(Func<Task<string>> query, Func<string, bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            var output = await query();
            if (condition(output) || DateTime.UtcNow > deadline) return output;
            await Task.Delay(100);
        }
    }

    public ValueTask DisposeAsync()
    {
        Host.Dispose();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: temp folder cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort: temp folder cleanup.
        }

        return ValueTask.CompletedTask;
    }

    private static void Copy(string source, string target)
    {
        System.IO.Directory.CreateDirectory(target);
        foreach (var file in System.IO.Directory.GetFiles(source))
            File.Copy(file, System.IO.Path.Combine(target, System.IO.Path.GetFileName(file)));
        foreach (var dir in System.IO.Directory.GetDirectories(source))
        {
            var name = System.IO.Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".callthread") continue;
            Copy(dir, System.IO.Path.Combine(target, name));
        }
    }

    public static async Task RestoreAsync(string dir, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", "restore SampleShop.slnx --verbosity quiet")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"dotnet restore failed:\n{await stdout}\n{await stderr}");
    }
}
