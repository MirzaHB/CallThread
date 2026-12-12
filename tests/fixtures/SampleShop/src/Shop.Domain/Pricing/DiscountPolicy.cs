namespace Shop.Domain.Pricing;

/// <summary>Base class for discount rules.</summary>
public abstract class DiscountPolicy
{
    public abstract decimal Apply(decimal subtotal);

    public virtual string Describe() => GetType().Name;
}

public class PercentageDiscount(decimal percent) : DiscountPolicy
{
    public decimal Percent { get; } = percent;

    public override decimal Apply(decimal subtotal) => subtotal * (1 - Percent / 100m);

    public override string Describe() => $"{Percent}% off";
}

public sealed class LoyaltyDiscount() : PercentageDiscount(5)
{
    public override string Describe() => "Loyalty 5%";
}

public sealed class NoDiscount : DiscountPolicy
{
    public override decimal Apply(decimal subtotal) => subtotal;
}

public static class DiscountPolicies
{
    public static DiscountPolicy FromCode(string? code) => code switch
    {
        null or "" => new NoDiscount(),
        "LOYAL" => new LoyaltyDiscount(),
        _ when code.StartsWith("PCT", StringComparison.Ordinal) => new PercentageDiscount(decimal.Parse(code[3..])),
        _ => new NoDiscount(),
    };
}
