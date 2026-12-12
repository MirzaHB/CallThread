using MediatR;
using Shop.Api;
using Shop.Api.Endpoints;
using Shop.Application;
using Shop.Domain.Orders;
using Shop.Infrastructure;
using Shop.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddApplication();
builder.Services.AddSingleton<IMediator, InProcessMediator>();
builder.Services.AddSingleton<ISender>(sp => sp.GetRequiredService<IMediator>());
builder.Services.AddSingleton<IPublisher>(sp => sp.GetRequiredService<IMediator>());
builder.Services.AddSingleton<IOrderRepository, InMemoryOrderRepository>();
builder.Services.AddHttpClient<IInventoryClient, HttpInventoryClient>(c => c.BaseAddress = new Uri("http://inventory/"));
builder.Services.AddDbContext<ShopDbContext>();
builder.Services.AddHostedService<RecurringOrderJob>();

var app = builder.Build();

app.MapControllers();
app.MapCatalog();
app.MapPost("/api/quick-buy", QuickBuyEndpoint.Handle);

app.Run();
