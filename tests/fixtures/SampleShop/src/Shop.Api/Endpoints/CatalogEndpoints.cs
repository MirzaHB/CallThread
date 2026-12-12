using Shop.Domain.Catalog;

namespace Shop.Api.Endpoints;

public static class CatalogEndpoints
{
    public static RouteGroupBuilder MapCatalog(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/catalog");

        group.MapGet("/", ListCategories);
        group.MapGet("/{name}", (string name) => FindCategory(name));

        var admin = group.MapGroup("/admin").RequireAuthorization();
        admin.MapDelete("/{name}", (string name) => Results.NoContent());

        return group;
    }

    private static IResult ListCategories() => Results.Ok(Array.Empty<string>());

    private static IResult FindCategory(string name) => Results.Ok(new Category(name).Name);
}
