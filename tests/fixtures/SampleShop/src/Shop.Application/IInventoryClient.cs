namespace Shop.Application;

public interface IInventoryClient
{
    Task<bool> ReserveAsync(string sku, int quantity, CancellationToken ct = default);
}
