using System.Net;
using Ordali.Client.Models;

namespace Ordali.Client.Demo;

// Items, warehouses and locations of the demo mode.
public sealed partial class DemoOrdaliApi
{
    public Task<IReadOnlyList<Product>> GetProductsAsync(string? search = null, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.ProductsView);
        lock (_lock)
        {
            IEnumerable<Product> query = _products;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                query = query.Where(p =>
                    p.Sku.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || p.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (p.Gtin?.Contains(term, StringComparison.Ordinal) ?? false));
            }

            return Result<IReadOnlyList<Product>>([.. query.OrderBy(p => p.Sku, StringComparer.Ordinal)]);
        }
    }

    public Task<Product> GetProductAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.ProductsView);
        lock (_lock)
        {
            return Result(FindProduct(id));
        }
    }

    public Task<Product> CreateProductAsync(ProductInput input, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.ProductsEdit);
        lock (_lock)
        {
            EnsureUniqueSku(input.Sku, null);
            var product = ToProduct(Guid.NewGuid(), input);
            _products.Add(product);
            return Result(product);
        }
    }

    public Task<Product> UpdateProductAsync(Guid id, ProductInput input, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.ProductsEdit);
        lock (_lock)
        {
            var index = _products.IndexOf(FindProduct(id));
            EnsureUniqueSku(input.Sku, id);
            var product = ToProduct(id, input);
            _products[index] = product;
            return Result(product);
        }
    }

    public Task<IReadOnlyList<Site>> GetSitesAsync(CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.LocationsView);
        return Result<IReadOnlyList<Site>>([DemoData.Getafe]);
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(Guid? siteId = null, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.LocationsView);
        lock (_lock)
        {
            return Result<IReadOnlyList<Location>>(
                [.. _locations.Where(l => siteId is null || l.SiteId == siteId).OrderBy(l => l.Code, StringComparer.Ordinal)]);
        }
    }

    public Task<Location> CreateLocationAsync(LocationInput input, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.LocationsEdit);
        lock (_lock)
        {
            var siteId = input.SiteId ?? DemoData.Getafe.Id;
            if (siteId != DemoData.Getafe.Id)
            {
                throw Invalid(nameof(LocationInput.SiteId), Text.Get("El almacén no existe."));
            }

            var code = input.Code.Trim().ToUpperInvariant();
            var existing = _locations.FirstOrDefault(l => l.SiteId == siteId && l.Code == code);
            if (existing is not null && !input.AllowDuplicate)
            {
                throw new ApiException(
                    HttpStatusCode.Conflict,
                    Text.Format("Ya existe la ubicación {0} en {1}. Si creas otra con el mismo código, al escanearlo habrá que elegir entre las dos.", existing.Code, existing.Zone));
            }

            var location = new Location(Guid.NewGuid(), siteId, code, input.Zone.Trim(), input.Type);
            _locations.Add(location);
            return Result(location);
        }
    }

    private Product FindProduct(Guid id) =>
        _products.FirstOrDefault(p => p.Id == id) ?? throw new ApiException(HttpStatusCode.NotFound, Text.Get("El artículo no existe."));

    private Location FindLocation(Guid id) =>
        _locations.FirstOrDefault(l => l.Id == id) ?? throw new ApiException(HttpStatusCode.NotFound, Text.Get("La ubicación no existe."));

    private void EnsureUniqueSku(string sku, Guid? exceptId)
    {
        if (_products.Any(p => p.Id != exceptId && string.Equals(p.Sku, sku.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            throw Invalid(nameof(ProductInput.Sku), Text.Get("Ya existe un artículo con ese SKU."));
        }
    }

    private Product ToProduct(Guid id, ProductInput input)
    {
        if (input.MaxStock > 0 && input.MaxStock < input.MinStock)
        {
            throw Invalid(nameof(ProductInput.MaxStock), Text.Get("El stock máximo no puede ser menor que el mínimo."));
        }

        if (input.SupplierId is { } supplierId && _suppliers.All(s => s.Id != supplierId))
        {
            throw Invalid(nameof(ProductInput.SupplierId), Text.Get("El distribuidor no existe."));
        }

        if (input.DefaultLocationId is { } locationId && _locations.All(l => l.Id != locationId))
        {
            throw Invalid(nameof(ProductInput.DefaultLocationId), Text.Get("La ubicación no existe."));
        }

        return new(
            id,
            input.Sku.Trim().ToUpperInvariant(),
            input.Name.Trim(),
            string.IsNullOrWhiteSpace(input.Gtin) ? null : input.Gtin.Trim(),
            input.Unit.Trim(),
            input.TracksLots,
            input.MinStock,
            input.DefaultLocationId,
            input.MaxStock,
            input.SupplierId);
    }
}
