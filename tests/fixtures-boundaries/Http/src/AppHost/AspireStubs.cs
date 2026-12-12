// Minimal stand-ins for Aspire's hosting API, so the fixture needs no packages.
namespace Aspire.Hosting;

public sealed class DistributedApplicationBuilder
{
    public DistributedApplicationBuilder AddProject(string name, string projectPath) => this;
}
