using Things.Server;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddGrpc();
builder.Services.AddSingleton<ThingStore>();
var app = builder.Build();
app.MapGrpcService<ThingsService>();
app.Run();
