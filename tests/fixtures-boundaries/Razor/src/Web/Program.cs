using Web.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents();
builder.Services.AddScoped<ICartService, CartService>();
builder.Build().Run();
