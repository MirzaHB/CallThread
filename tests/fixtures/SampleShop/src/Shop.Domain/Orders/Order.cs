namespace Shop.Domain.Orders;

/// <summary>A customer order made of one or more lines.</summary>
public sealed partial class Order
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string CustomerId { get; init; } = "";
    public Customer? Customer { get; set; }
    public List<OrderLine> Lines { get; } = new();
    public string? DiscountCode { get; set; }

    /// <summary>Sum of all line totals before discounts.</summary>
    public decimal Subtotal => Lines.Sum(l => l.Total);
}

public sealed record OrderLine(string Sku, int Quantity, decimal UnitPrice)
{
    public decimal Total => Quantity * UnitPrice;
}

/// <summary>Incoming request to place an order.</summary>
public sealed record OrderRequest(string CustomerId, IReadOnlyList<OrderLine> Lines, string? DiscountCode);
