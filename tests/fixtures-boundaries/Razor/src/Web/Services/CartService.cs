using System.Text.Json.Serialization;

namespace Web.Services;

public sealed record Order(string Buyer, int Lines);

public interface ICartService
{
    Task<Order> CheckoutAsync(string buyer);
}

public sealed class CartService : ICartService
{
    public Task<Order> CheckoutAsync(string buyer) => Task.FromResult(new Order(buyer, 1));
}

/// <summary>Makes System.Text.Json generate code that refers to Order.</summary>
[JsonSerializable(typeof(Order))]
internal sealed partial class CartJson : JsonSerializerContext;
