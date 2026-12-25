using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CallThread.Core.Impact;

/// <summary>Thrown when git is missing or a git command fails in a way the caller should report.</summary>
public sealed class GitException(string message) : Exception(message);

/// <summary>The changed files for a scope, and the commit their "old" side is read from.</summary>
/// <param name="GitRoot">Repository root; file paths are relative to it.</param>
/// <param name="Files">The changed files.</param>
/// <param name="Base">The ref and commit compared against.</param>
/// <param name="OldCommit">Commit (or tree) holding the old text; null when the repo has no commits.</param>
/// <param name="NewFromIndex">True for scope "staged": the new side is the index, not the working tree.</param>
public sealed record DiffSet(
    string GitRoot,
    IReadOnlyList<FileChange> Files,
    string? OldCommit,
    ImpactBase? Base,
    bool NewFromIndex);

/// <summary>Runs git and parses <c>git diff --unified=0</c> output. Read-only: never changes the repo.</summary>
public static partial class GitDiff
{
    private const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    /// <summary>The repository root containing <paramref name="directory"/>, or null when it isn't in a git repo (or git is missing).</summary>
    public static async Task<string?> FindRootAsync(string directory, CancellationToken ct)
    {
        try
        {
            var (code, stdout, _) = await RunAsync(directory, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
            if (code != 0) return null;

            // Git resolves symlinks (macOS: /var → /private/var), but the solution's paths keep the spelling it
            // was opened with. Use the root as seen from there, or no changed file would match a document.
            for (var dir = Path.GetFullPath(directory); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                if (Path.Exists(Path.Combine(dir, ".git"))) return dir;
            }

            return Path.GetFullPath(stdout.Trim());
        }
        catch (GitException)
        {
            return null;
        }
    }

    /// <summary>Computes the changes for <paramref name="scope"/> by running git.</summary>
    public static async Task<DiffSet> ComputeAsync(string gitRoot, string scope, string? baseRef, CancellationToken ct)
    {
        var head = await TryRevParseAsync(gitRoot, "HEAD", ct).ConfigureAwait(false);
        switch (scope)
        {
            case "staged":
                {
                    var old = head ?? EmptyTree;
                    var diff = await RunCheckedAsync(gitRoot, [.. DiffArgs, "--cached", old], ct).ConfigureAwait(false);
                    return new DiffSet(gitRoot, Parse(diff), head, head is null ? null : new ImpactBase("HEAD", head), NewFromIndex: true);
                }

            case "branch":
                {
                    if (head is null) throw new GitException("The repository has no commits yet, so there is no branch to compare with.");
                    var (resolvedRef, refCommit) = await ResolveBaseAsync(gitRoot, baseRef, ct).ConfigureAwait(false);
                    var (code, mergeBase, err) = await RunAsync(gitRoot, ["merge-base", "HEAD", refCommit], ct).ConfigureAwait(false);
                    if (code != 0) throw new GitException($"No merge base between HEAD and {resolvedRef}: {err.Trim()}");
                    mergeBase = mergeBase.Trim();
                    var diff = await RunCheckedAsync(gitRoot, [.. DiffArgs, mergeBase], ct).ConfigureAwait(false);
                    var files = Parse(diff).Concat(await UntrackedAsync(gitRoot, ct).ConfigureAwait(false)).ToList();
                    return new DiffSet(gitRoot, files, mergeBase, new ImpactBase(resolvedRef, mergeBase), NewFromIndex: false);
                }

            default:
                {
                    var old = head ?? EmptyTree;
                    var diff = await RunCheckedAsync(gitRoot, [.. DiffArgs, old], ct).ConfigureAwait(false);
                    var files = Parse(diff).Concat(await UntrackedAsync(gitRoot, ct).ConfigureAwait(false)).ToList();
                    return new DiffSet(gitRoot, files, head, head is null ? null : new ImpactBase("HEAD", head), NewFromIndex: false);
                }
        }
    }

    /// <summary>Old-side commit/base info for caller-supplied changes.</summary>
    public static async Task<(string? OldCommit, ImpactBase? Base)> OldSideAsync(string gitRoot, string scope, string? baseRef, CancellationToken ct)
    {
        var head = await TryRevParseAsync(gitRoot, "HEAD", ct).ConfigureAwait(false);
        if (scope != "branch" || head is null)
            return (head, head is null ? null : new ImpactBase("HEAD", head));

        var (resolvedRef, refCommit) = await ResolveBaseAsync(gitRoot, baseRef, ct).ConfigureAwait(false);
        var (code, mergeBase, _) = await RunAsync(gitRoot, ["merge-base", "HEAD", refCommit], ct).ConfigureAwait(false);
        return code == 0 ? (mergeBase.Trim(), new ImpactBase(resolvedRef, mergeBase.Trim())) : (head, new ImpactBase("HEAD", head));
    }

    /// <summary>File text at a commit (<c>git show commit:path</c>), or null when it doesn't exist there.</summary>
    public static async Task<string?> ShowAsync(string gitRoot, string? commit, string path, CancellationToken ct)
    {
        if (commit is null) return null;
        var (code, stdout, _) = await RunAsync(gitRoot, ["show", $"{commit}:{path}"], ct).ConfigureAwait(false);
        return code == 0 ? stdout : null;
    }

    /// <summary>File text in the index (<c>git show :path</c>).</summary>
    public static async Task<string?> ShowIndexAsync(string gitRoot, string path, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(gitRoot, ["show", $":{path}"], ct).ConfigureAwait(false);
        return code == 0 ? stdout : null;
    }

    private static readonly string[] DiffArgs =
        ["-c", "core.quotePath=false", "diff", "--unified=0", "--no-color", "--no-ext-diff", "--find-renames"];

    private static async Task<(string Ref, string Commit)> ResolveBaseAsync(string gitRoot, string? baseRef, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(baseRef))
        {
            var commit = await TryRevParseAsync(gitRoot, baseRef, ct).ConfigureAwait(false)
                ?? throw new GitException($"Unknown git ref '{baseRef}'.");
            return (baseRef, commit);
        }

        var (code, upstream, _) = await RunAsync(gitRoot, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"], ct).ConfigureAwait(false);
        if (code == 0 && upstream.Trim().Length > 0 && await TryRevParseAsync(gitRoot, upstream.Trim(), ct).ConfigureAwait(false) is { } up)
            return (upstream.Trim(), up);

        foreach (var candidate in new[] { "origin/HEAD", "main", "master" })
        {
            if (await TryRevParseAsync(gitRoot, candidate, ct).ConfigureAwait(false) is { } commit)
                return (candidate, commit);
        }

        throw new GitException("No base branch found (no upstream, origin/HEAD, main or master). Pass base=<ref>.");
    }

    private static async Task<string?> TryRevParseAsync(string gitRoot, string rev, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(gitRoot, ["rev-parse", "--verify", "--quiet", rev + "^{commit}"], ct).ConfigureAwait(false);
        return code == 0 ? stdout.Trim() : null;
    }

    private static async Task<List<FileChange>> UntrackedAsync(string gitRoot, CancellationToken ct)
    {
        var listing = await RunCheckedAsync(gitRoot, ["ls-files", "--others", "--exclude-standard", "-z"], ct).ConfigureAwait(false);
        var result = new List<FileChange>();
        foreach (var path in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(gitRoot, path);
            var lines = 0;
            try
            {
                lines = CountLines(await File.ReadAllTextAsync(full, ct).ConfigureAwait(false));
            }
            catch (IOException)
            {
                // Unreadable (locked/binary-ish): report the file without line counts.
            }

            result.Add(new FileChange
            {
                Path = path.Replace('\\', '/'),
                Status = "added",
                Hunks = lines == 0 ? [] : [new DiffHunk(0, 0, 1, lines)],
            });
        }

        return result;
    }

    public static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var count = text.Count(c => c == '\n');
        return text[^1] == '\n' ? count : count + 1;
    }

    [GeneratedRegex(@"^@@ -(?<os>\d+)(,(?<ol>\d+))? \+(?<ns>\d+)(,(?<nl>\d+))? @@")]
    private static partial Regex HunkHeader();

    /// <summary>Parses unified diff output (as produced with --unified=0) into file changes.</summary>
    public static List<FileChange> Parse(string diff)
    {
        var files = new List<FileChange>();
        string? oldPath = null, newPath = null, status = null;
        var hunks = new List<DiffHunk>();

        void Flush()
        {
            if (newPath is null && oldPath is null) return;
            var path = newPath ?? oldPath!;
            var st = status ?? "modified";
            files.Add(new FileChange
            {
                Path = path,
                Status = st,
                OldPath = st == "renamed" ? oldPath : null,
                Hunks = [.. hunks],
            });
            oldPath = newPath = status = null;
            hunks = [];
        }

        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                var (a, b) = SplitDiffGitLine(line["diff --git ".Length..]);
                oldPath = a;
                newPath = b;
            }
            else if (line.StartsWith("new file mode", StringComparison.Ordinal)) status = "added";
            else if (line.StartsWith("deleted file mode", StringComparison.Ordinal)) status = "deleted";
            else if (line.StartsWith("rename from ", StringComparison.Ordinal)) { oldPath = Unquote(line["rename from ".Length..]); status = "renamed"; }
            else if (line.StartsWith("rename to ", StringComparison.Ordinal)) { newPath = Unquote(line["rename to ".Length..]); status = "renamed"; }
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                var p = line[4..];
                if (p != "/dev/null") oldPath = StripPrefix(Unquote(p), "a/");
            }
            else if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var p = line[4..];
                if (p == "/dev/null") { newPath = null; status = "deleted"; }
                else newPath = StripPrefix(Unquote(p), "b/");
            }
            else if (HunkHeader().Match(line) is { Success: true } m)
            {
                hunks.Add(new DiffHunk(
                    Int(m.Groups["os"].Value),
                    m.Groups["ol"].Success ? Int(m.Groups["ol"].Value) : 1,
                    Int(m.Groups["ns"].Value),
                    m.Groups["nl"].Success ? Int(m.Groups["nl"].Value) : 1));
            }
        }

        Flush();
        // A deleted file keeps its old path as Path.
        return files;

        static int Int(string s) => int.Parse(s, CultureInfo.InvariantCulture);
    }

    private static (string A, string B) SplitDiffGitLine(string rest)
    {
        // "a/x b/y" (paths may contain spaces; quoted when they contain special characters).
        if (rest.StartsWith('"'))
        {
            var close = rest.IndexOf("\" ", 1, StringComparison.Ordinal);
            if (close > 0)
                return (StripPrefix(Unquote(rest[..(close + 1)]), "a/"), StripPrefix(Unquote(rest[(close + 2)..]), "b/"));
        }

        var mid = rest.IndexOf(" b/", StringComparison.Ordinal);
        return mid > 0 ? (StripPrefix(rest[..mid], "a/"), StripPrefix(rest[(mid + 1)..], "b/")) : (rest, rest);
    }

    private static string StripPrefix(string s, string prefix) => s.StartsWith(prefix, StringComparison.Ordinal) ? s[prefix.Length..] : s;

    private static string Unquote(string s)
    {
        s = s.TrimEnd('\t');
        if (s.Length < 2 || s[0] != '"' || s[^1] != '"') return s;
        var bytes = new List<byte>();
        for (var i = 1; i < s.Length - 1; i++)
        {
            var c = s[i];
            if (c != '\\' || i + 1 >= s.Length - 1)
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
                continue;
            }

            var n = s[++i];
            if (n is >= '0' and <= '7' && i + 2 < s.Length - 1)
            {
                bytes.Add(Convert.ToByte(s.Substring(i, 3), 8));
                i += 2;
                continue;
            }

            bytes.Add((byte)(n switch { 'n' => '\n', 't' => '\t', '"' => '"', '\\' => '\\', _ => n }));
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static async Task<string> RunCheckedAsync(string cwd, string[] args, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(cwd, args, ct).ConfigureAwait(false);
        if (code != 0) throw new GitException($"git {string.Join(' ', args)} failed: {stderr.Trim()}");
        return stdout;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string cwd, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            // Our own stdin carries the MCP protocol; on Windows a child that inherits it can block forever.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0"; // read-only: don't touch the index lock
        psi.Environment["LC_ALL"] = "C";

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new GitException($"git is not available: {e.Message}");
        }

        if (process is null) throw new GitException("git could not be started.");
        using (process)
        {
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
    }
}
