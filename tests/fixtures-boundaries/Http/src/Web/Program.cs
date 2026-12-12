using Web;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient<OrdersClient>(c => c.BaseAddress = new("http://orders-api"));
builder.Build().Run();
