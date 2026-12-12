using Radar.Core;
using Radar.Server;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSignalR();
builder.Services.AddSingleton<RadialRadarFrameSource>();
builder.Services.AddSingleton<RadarImageProcessor>();
builder.Services.AddSingleton<RadarService>();
var app = builder.Build();
app.MapHub<RadarHub>("/hubs/radar");
app.MapHub<AmsHub>("/hubs/ams");
app.Run();
