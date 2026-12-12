namespace Orders.Api;

public static class OrdersApi
{
    public static IResult CreateOrder(OrderStore store)
    {
        store.Save();
        return Results.Ok();
    }

    public static IResult GetOrder(int id) => Results.Ok(id);
}

public sealed class OrderStore
{
    public void Save()
    {
    }
}
