using System.Runtime.CompilerServices;

namespace CallThread.Tests.Infrastructure;

internal static class BuildServers
{
    /// <summary>
    /// Fixtures run <c>dotnet restore</c> and read its output to the end. MSBuild normally leaves worker processes
    /// behind that inherit that output, so the read would last until they exit, up to 15 minutes later.
    /// </summary>
    [ModuleInitializer]
    internal static void DisableNodeReuse() => Environment.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");
}
