namespace Shop.Domain.Orders;

/// <summary>Validates an order request before it is placed.</summary>
public interface IOrderValidator
{
    /// <summary>Returns the list of validation errors; empty when valid.</summary>
    IReadOnlyList<string> Validate(OrderRequest request);
}

public sealed class OrderValidator : IOrderValidator
{
    public IReadOnlyList<string> Validate(OrderRequest request)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(request.CustomerId)) errors.Add("CustomerId is required.");
        if (request.Lines.Count == 0) errors.Add("At least one line is required.");
        return errors;
    }
}
