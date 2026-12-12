using Orders.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
var app = builder.Build();

var api = app.MapGroup("api/orders");
api.MapPost("/", OrdersApi.CreateOrder);
api.MapGet("{id:int}", OrdersApi.GetOrder);
app.MapControllers();
app.Run();
