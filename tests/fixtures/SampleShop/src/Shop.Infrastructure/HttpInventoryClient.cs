using Shop.Application;

namespace Shop.Infrastructure;

public sealed class HttpInventoryClient(HttpClient http) : IInventoryClient
{
    public async Task<bool> ReserveAsync(string sku, int quantity, CancellationToken ct = default)
    {
        using var response = await http.PostAsync($"reserve/{sku}?qty={quantity}", null, ct);
        return response.IsSuccessStatusCode;
    }
}
