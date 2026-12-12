namespace Shop.Domain.Orders;

/// <summary>Someone who places orders.</summary>
public sealed class Customer
{
    public string Id { get; init; } = "";
    public string Name { get; set; } = "";
    public string? Email { get; set; }
    public List<Order> Orders { get; } = new();
}
