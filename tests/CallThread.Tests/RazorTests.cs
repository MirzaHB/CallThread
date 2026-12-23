using System.Diagnostics;
using CallThread.Core.Queries;
using CallThread.Core.Workspace;
using CallThread.Tests.Infrastructure;

namespace CallThread.Tests;

/// <summary>
/// Code in .razor files is found and shown at its .razor line, and other generated code doesn't crowd out
/// answers (live eShop sessions went back to grep for both).
/// </summary>
public sealed class RazorTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "callthread-razor-" + Guid.NewGuid().ToString("N")[..8]);
    private WorkspaceHost _host = null!;
    private CodeQueries _queries = null!;

    public async ValueTask InitializeAsync()
    {
        Copy(Path.Combine(SampleShopFixture.RepoRoot, "tests", "fixtures-boundaries", "Razor"), _dir);
        using var restore = Process.Start(new ProcessStartInfo("dotnet", "restore Razor.slnx --verbosity quiet") { WorkingDirectory = _dir })!;
        await restore.WaitForExitAsync(_ct);
        Assert.Equal(0, restore.ExitCode);
        _host = new WorkspaceHost(new WorkspaceOptions { SolutionPath = Path.Combine(_dir, "Razor.slnx"), LoadWaitTimeout = TimeSpan.FromMinutes(5) });
        await _host.GetSolutionAsync(_ct);
        _queries = new CodeQueries(_host);
    }

    public ValueTask DisposeAsync()
    {
        _host?.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless.
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task RazorCode_IsFoundAndShownAtItsRazorLine()
    {
        const string Checkout = "src/Web/Components/Checkout.razor";

        Assert.Contains($"{Checkout}:13", await _queries.FindSymbolAsync("HandleSubmit", ct: _ct), StringComparison.Ordinal);

        var flow = await _queries.TraceFlowAsync("HandleSubmitAsync", bodies: true, ct: _ct);
        Assert.Contains($"Checkout.HandleSubmitAsync  {Checkout}:13", flow, StringComparison.Ordinal);
        Assert.Contains("CartService.CheckoutAsync", flow, StringComparison.Ordinal);
        Assert.Contains($"// {Checkout}:13-16", flow, StringComparison.Ordinal);

        var references = await _queries.FindReferencesAsync("ICartService.CheckoutAsync", showCode: true, ct: _ct);
        Assert.Contains($"  {Checkout}\n    15   Checkout.HandleSubmitAsync  | placed = await Cart.CheckoutAsync(buyer);", references, StringComparison.Ordinal);

        Assert.Contains($"{Checkout}:15", await _queries.CallersAsync("ICartService.CheckoutAsync", ct: _ct), StringComparison.Ordinal);

        // A component used as a tag: the tag's line.
        var component = await _queries.FindReferencesAsync("CartSummary", ct: _ct);
        Assert.Contains($"  {Checkout}\n    5    (markup)", component, StringComparison.Ordinal);

        // Printed locations work as input; a component's source is its .razor file.
        Assert.StartsWith($"// {Checkout}:13-16\nprivate async Task HandleSubmitAsync()", await _queries.GetSourceAsync($"{Checkout}:14", ct: _ct), StringComparison.Ordinal);
        Assert.StartsWith($"// {Checkout}:1-18\n@page \"/checkout\"", await _queries.GetSourceAsync("Checkout", ct: _ct), StringComparison.Ordinal);

        foreach (var output in new[] { flow, references, component }) Assert.DoesNotContain(".g.cs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneratedReferences_AreCountedNotListed()
    {
        var references = await _queries.FindReferencesAsync("Order", ct: _ct);
        Assert.DoesNotContain(".g.cs", references, StringComparison.Ordinal);
        Assert.Contains("(rebuilt by tools; not listed)", references, StringComparison.Ordinal);
        Assert.Contains("src/Web/Services/CartService.cs", references, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditedRazorFile_IsReflectedInAnswers()
    {
        await _queries.FindSymbolAsync("HandleSubmitAsync", ct: _ct);
        var path = Path.Combine(_dir, "src", "Web", "Components", "Checkout.razor");
        var text = await File.ReadAllTextAsync(path, _ct);
        await File.WriteAllTextAsync(path, "\n" + text.Replace("HandleSubmitAsync", "PlaceOrderAsync", StringComparison.Ordinal), _ct);

        var output = await TempSampleShop.EventuallyAsync(
            () => _queries.FindSymbolAsync("PlaceOrderAsync", ct: _ct), o => o.Contains("Checkout.razor", StringComparison.Ordinal));
        Assert.Contains("src/Web/Components/Checkout.razor:14", output, StringComparison.Ordinal);
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(from, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj")) continue;
            var target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
