using Shop.Api;
using Shop.Application;
using Shop.Domain.Orders;
using Shop.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddScoped<IOrderService, OrderService>();
builder.Services.AddScoped<IOrderValidator, OrderValidator>();
builder.Services.AddSingleton<IOrderRepository, InMemoryOrderRepository>();
builder.Services.AddHttpClient<IInventoryClient, HttpInventoryClient>(c => c.BaseAddress = new Uri("http://inventory/"));
builder.Services.AddHostedService<RecurringOrderJob>();

var app = builder.Build();

app.MapControllers();
app.MapPost("/api/quick-buy", QuickBuyEndpoint.Handle);

app.Run();
