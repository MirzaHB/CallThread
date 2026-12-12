namespace Shop.Domain.Catalog;

public interface IEntity
{
    Guid Id { get; }
}

/// <summary>A node in the product catalog tree.</summary>
public interface ICatalogNode : IEntity
{
    string Name { get; }

    int CountProducts();
}

public abstract class CatalogNode(string name) : ICatalogNode
{
    public Guid Id { get; } = Guid.NewGuid();

    public string Name { get; } = name;

    public Category? Parent { get; internal set; }

    public abstract int CountProducts();
}

public sealed class Category(string name) : CatalogNode(name)
{
    private readonly List<CatalogNode> _children = [];

    public void Add(CatalogNode child)
    {
        child.Parent = this;
        _children.Add(child);
    }

    public override int CountProducts() => _children.Sum(c => c.CountProducts());

    /// <summary>Distance from the root category.</summary>
    public int Depth() => Parent is null ? 0 : Parent.Depth() + 1;
}

public sealed class Product(string name, string sku) : CatalogNode(name)
{
    public string Sku { get; } = sku;

    public override int CountProducts() => 1;
}
