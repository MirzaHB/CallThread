var app = WebApplication.CreateBuilder(args).Build();

// Same route as Orders.Api: a client whose base address names orders-api must not land here.
app.MapPost("api/orders", Other.Api.OtherOrders.Create);
app.Run();

namespace Other.Api
{
    public static class OtherOrders
    {
        public static IResult Create() => Results.Ok();
    }
}
