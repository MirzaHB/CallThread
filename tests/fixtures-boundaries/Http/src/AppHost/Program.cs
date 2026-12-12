using Aspire.Hosting;

var builder = new DistributedApplicationBuilder();
builder.AddProject("orders-api", "../Orders.Api");
builder.AddProject("other-api", "../Other.Api");
