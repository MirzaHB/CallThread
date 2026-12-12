using System.Runtime.CompilerServices;

namespace CallThread.Tests.Infrastructure;

/// <summary>
/// Minimal snapshot assertions: tool output is the product, so each test pins the exact text in
/// Snapshots/{Class}.{Test}.txt. Set CALLTHREAD_UPDATE_SNAPSHOTS=1 to rewrite them after an
/// intended change, then review the diff in git. Missing snapshots are written on first run
/// (and fail on CI so they are never silently created there).
/// </summary>
public static class Snapshot
{
    public static void Match(
        string actual,
        string? suffix = null,
        [CallerFilePath] string callerFile = "",
        [CallerMemberName] string callerName = "")
    {
        var dir = Path.Combine(Path.GetDirectoryName(callerFile)!, "Snapshots");
        if (!Directory.Exists(dir))
            dir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(callerFile)!)!, "Snapshots");

        var name = $"{Path.GetFileNameWithoutExtension(callerFile)}.{callerName}{(suffix is null ? "" : "." + suffix)}.txt";
        var path = Path.Combine(dir, name);
        actual = actual.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd() + "\n";

        var update = Environment.GetEnvironmentVariable("CALLTHREAD_UPDATE_SNAPSHOTS") == "1";
        if (!File.Exists(path) || update)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, actual);
            if (Environment.GetEnvironmentVariable("CI") == "true" && !update)
                Assert.Fail($"Snapshot {name} was missing. Run the tests locally and commit it.");
            return;
        }

        var expected = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(expected, actual);
    }
}
