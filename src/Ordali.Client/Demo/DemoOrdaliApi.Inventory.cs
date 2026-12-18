using System.Net;
using Ordali.Client.Models;

namespace Ordali.Client.Demo;

// Stock, movements, receipts and put-away of the demo mode.
public sealed partial class DemoOrdaliApi
{
    public Task<IReadOnlyList<StockItem>> GetStockAsync(Guid? productId = null, Guid? locationId = null, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.StockView);
        lock (_lock)
        {
            var items = _stock
                .Where(s => s.Quantity != 0)
                .Where(s => productId is null || s.ProductId == productId)
                .Where(s => locationId is null || s.LocationId == locationId)
                .Select(ToStockItem)
                .OrderBy(s => s.Sku, StringComparer.Ordinal)
                .ThenBy(s => s.LocationCode, StringComparer.Ordinal)
                .ToList();
            return Result<IReadOnlyList<StockItem>>(items);
        }
    }

    public Task<IReadOnlyList<Movement>> GetMovementsAsync(int take = 50, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.MovementsView);
        lock (_lock)
        {
            return Result<IReadOnlyList<Movement>>([.. _movements.OrderByDescending(m => m.CreatedAt).Take(take)]);
        }
    }

    public Task<Movement> CreateMovementAsync(MovementInput input, CancellationToken cancellationToken = default)
    {
        var user = Ensure(Permissions.MovementsCreate);
        if (input.Type == MovementType.Receipt)
        {
            throw Invalid(nameof(MovementInput.Type), Text.Get("Las entradas se registran en Entradas y se ubican con traslados."));
        }

        if (input.Type == MovementType.Adjustment && !user.Can(Permissions.MovementsAdjust))
        {
            throw new ApiException(HttpStatusCode.Forbidden, Text.Get("Tu perfil no permite hacer ajustes de inventario."));
        }

        lock (_lock)
        {
            return Result(Apply(input, user.Name, _time.GetUtcNow()));
        }
    }

    public Task<IReadOnlyList<Receipt>> GetReceiptsAsync(bool pendingOnly = false, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.MovementsView);
        lock (_lock)
        {
            return Result<IReadOnlyList<Receipt>>([.. _receipts
                .Where(r => !pendingOnly || r.CompletedAt is null)
                .OrderByDescending(r => r.CreatedAt)
                .Select(ToReceipt)]);
        }
    }

    public Task<Receipt> GetReceiptAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Ensure(Permissions.MovementsView);
        lock (_lock)
        {
            return Result(ToReceipt(FindReceipt(id)));
        }
    }

    public Task<Receipt> CreateReceiptAsync(ReceiptInput input, CancellationToken cancellationToken = default)
    {
        var user = Ensure(Permissions.MovementsCreate);
        lock (_lock)
        {
            return Result(ToReceipt(Receive(input, user.Name, _time.GetUtcNow())));
        }
    }

    public Task<Receipt> PutAwayAsync(Guid receiptId, PutAwayInput input, CancellationToken cancellationToken = default)
    {
        var user = Ensure(Permissions.MovementsCreate);
        lock (_lock)
        {
            return Result(ToReceipt(PutAway(FindReceipt(receiptId), input, user.Name, _time.GetUtcNow())));
        }
    }

    private Movement Apply(MovementInput input, string userName, DateTimeOffset at, string? reference = null)
    {
        var errors = MovementRules.Validate(input, Text.Get);
        if (errors.Count > 0)
        {
            throw new ApiException(HttpStatusCode.BadRequest, Text.Get("Revisa los datos del movimiento."), errors);
        }

        var product = FindProduct(input.ProductId!.Value);
        var lot = string.IsNullOrWhiteSpace(input.Lot) ? null : input.Lot.Trim();
        if (product.TracksLots && lot is null)
        {
            throw Invalid(nameof(MovementInput.Lot), Text.Get("Este artículo se controla por lotes: indica el lote."));
        }

        if (!product.TracksLots)
        {
            lot = null;
        }

        var from = input.FromLocationId is { } fromId ? FindLocation(fromId) : null;
        var to = input.ToLocationId is { } toId ? FindLocation(toId) : null;

        switch (input.Type)
        {
            case MovementType.Receipt:
                Line(product.Id, to!.Id, lot).Quantity += input.Quantity;
                break;
            case MovementType.Shipment:
                Take(product, from!, lot, input.Quantity);
                break;
            case MovementType.Transfer:
                Take(product, from!, lot, input.Quantity);
                Line(product.Id, to!.Id, lot).Quantity += input.Quantity;
                break;
            case MovementType.Adjustment:
                var line = Line(product.Id, to!.Id, lot);
                if (line.Quantity + input.Quantity < 0)
                {
                    throw new ApiException(HttpStatusCode.Conflict, Text.Format("El ajuste dejaría el stock en negativo (hay {0:0.##}).", line.Quantity));
                }

                line.Quantity += input.Quantity;
                break;
        }

        var movement = new Movement(
            Guid.NewGuid(), input.Type, product.Id, product.Sku, lot, from?.Code, to?.Code,
            input.Quantity, string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim(), userName, at, reference);
        _movements.Add(movement);
        return movement;
    }

    // Same two steps as the API: the receipt brings the goods into the dock, put-away moves them out.
    private DemoReceipt Receive(ReceiptInput input, string userName, DateTimeOffset at)
    {
        if (input.Lines.Count == 0)
        {
            throw Invalid(nameof(ReceiptInput.Lines), Text.Get("Añade al menos un artículo."));
        }

        var lines = new List<DemoReceiptLine>();
        var errors = new List<string>();
        for (var i = 0; i < input.Lines.Count; i++)
        {
            var line = input.Lines[i];
            var product = _products.FirstOrDefault(p => p.Id == line.ProductId);
            if (product is null)
            {
                errors.Add(Text.Format("Línea {0}: el artículo no existe.", i + 1));
                continue;
            }

            var lot = product.TracksLots && !string.IsNullOrWhiteSpace(line.Lot) ? line.Lot.Trim() : null;
            if (product.TracksLots && lot is null)
            {
                errors.Add(Text.Format("Línea {0}: {1} se controla por lotes, indica el lote.", i + 1, product.Sku));
            }

            if (line.Quantity <= 0)
            {
                errors.Add(Text.Format("Línea {0}: la cantidad tiene que ser mayor que cero.", i + 1));
            }

            var existing = lines.FirstOrDefault(l => l.ProductId == product.Id && string.Equals(l.Lot, lot, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Quantity += line.Quantity;
            }
            else
            {
                lines.Add(new DemoReceiptLine { ProductId = product.Id, Lot = lot, Quantity = line.Quantity });
            }
        }

        if (errors.Count > 0)
        {
            throw new ApiException(HttpStatusCode.BadRequest, Text.Get("Revisa las líneas de la entrada."), new Dictionary<string, string[]> { [nameof(ReceiptInput.Lines)] = [.. errors] });
        }

        var code = string.IsNullOrWhiteSpace(input.Code) ? NextReceiptCode() : input.Code.Trim().ToUpperInvariant();
        if (_receipts.Any(r => r.Code == code))
        {
            throw Invalid(nameof(ReceiptInput.Code), Text.Format("Ya hay una entrada con el código {0}.", code));
        }

        var dock = _locations.Where(l => l.Type == LocationType.Receiving).OrderBy(l => l.Code, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new ApiException(HttpStatusCode.Conflict, Text.Get("No hay ninguna ubicación de recepción donde dejar la mercancía. Crea una de tipo Recepción."));
        var reference = string.IsNullOrWhiteSpace(input.Reference) ? null : input.Reference.Trim();
        foreach (var line in lines)
        {
            Apply(
                new MovementInput { Type = MovementType.Receipt, ProductId = line.ProductId, ToLocationId = dock.Id, Lot = line.Lot, Quantity = line.Quantity, Reason = reference },
                userName, at, code);
        }

        var receipt = new DemoReceipt
        {
            Id = Guid.NewGuid(), Code = code, Reference = reference, DockLocationId = dock.Id, UserName = userName, CreatedAt = at, Lines = lines,
        };
        _receipts.Add(receipt);
        return receipt;
    }

    private DemoReceipt PutAway(DemoReceipt receipt, PutAwayInput input, string userName, DateTimeOffset at)
    {
        var errors = new Dictionary<string, string[]>();
        if (input.ProductId is null)
        {
            errors[nameof(PutAwayInput.ProductId)] = [Text.Get("Escanea o elige el artículo.")];
        }

        if (input.ToLocationId is null)
        {
            errors[nameof(PutAwayInput.ToLocationId)] = [Text.Get("Escanea o elige la ubicación de destino.")];
        }
        else if (input.ToLocationId == receipt.DockLocationId)
        {
            errors[nameof(PutAwayInput.ToLocationId)] = [Text.Get("El destino tiene que ser distinto del muelle de recepción.")];
        }

        if (input.Quantity <= 0)
        {
            errors[nameof(PutAwayInput.Quantity)] = [Text.Get("Escribe la cantidad que mueves.")];
        }

        if (errors.Count > 0)
        {
            throw new ApiException(HttpStatusCode.BadRequest, Text.Get("Revisa los datos del traslado."), errors);
        }

        var lot = string.IsNullOrWhiteSpace(input.Lot) ? null : input.Lot.Trim();
        var candidates = receipt.Lines.Where(l => l.ProductId == input.ProductId).ToList();
        if (candidates.Count == 0)
        {
            throw Invalid(nameof(PutAwayInput.ProductId), Text.Format("Ese artículo no está en la entrada {0}.", receipt.Code));
        }

        var line = lot is null && candidates.Count == 1
            ? candidates[0]
            : candidates.FirstOrDefault(l => string.Equals(l.Lot, lot, StringComparison.OrdinalIgnoreCase))
              ?? throw Invalid(nameof(PutAwayInput.Lot), lot is null ? Text.Get("Indica el lote.") : Text.Format("El lote {0} no está en la entrada {1}.", lot, receipt.Code));

        var pending = line.Quantity - line.PutAway;
        if (pending <= 0)
        {
            throw new ApiException(HttpStatusCode.Conflict, Text.Get("Este artículo ya está ubicado del todo."));
        }

        if (input.Quantity > pending)
        {
            throw Invalid(nameof(PutAwayInput.Quantity), Text.Format("Solo quedan {0:0.##} por ubicar.", pending));
        }

        Apply(
            new MovementInput
            {
                Type = MovementType.Transfer, ProductId = line.ProductId, FromLocationId = receipt.DockLocationId,
                ToLocationId = input.ToLocationId, Lot = line.Lot, Quantity = input.Quantity,
            },
            userName, at, receipt.Code);
        line.PutAway += input.Quantity;
        if (receipt.Lines.All(l => l.PutAway >= l.Quantity))
        {
            receipt.CompletedAt = at;
        }

        return receipt;
    }

    private string NextReceiptCode()
    {
        for (var n = _receipts.Count + 1; ; n++)
        {
            var code = $"ENT-{n:D4}";
            if (_receipts.All(r => r.Code != code))
            {
                return code;
            }
        }
    }

    private DemoReceipt FindReceipt(Guid id) =>
        _receipts.FirstOrDefault(r => r.Id == id) ?? throw new ApiException(HttpStatusCode.NotFound, Text.Get("La entrada no existe."));

    private Receipt ToReceipt(DemoReceipt receipt) => new(
        receipt.Id,
        receipt.Code,
        receipt.Reference,
        receipt.DockLocationId,
        FindLocation(receipt.DockLocationId).Code,
        receipt.CompletedAt is null ? ReceiptStatus.Pending : ReceiptStatus.Completed,
        receipt.UserName,
        receipt.CreatedAt,
        receipt.CompletedAt,
        [.. receipt.Lines
            .Select(l => (Line: l, Product: FindProduct(l.ProductId)))
            .OrderBy(x => x.Product.Sku, StringComparer.Ordinal)
            .ThenBy(x => x.Line.Lot, StringComparer.Ordinal)
            .Select(x => new ReceiptLine(
                x.Product.Id, x.Product.Sku, x.Product.Name, x.Product.Gtin, x.Product.Unit, x.Line.Lot,
                x.Line.Quantity, x.Line.PutAway, x.Line.Quantity - x.Line.PutAway, x.Product.DefaultLocationId,
                x.Product.DefaultLocationId is { } d ? _locations.FirstOrDefault(l => l.Id == d)?.Code : null))]);

    private void Take(Product product, Location from, string? lot, decimal quantity)
    {
        var line = _stock.FirstOrDefault(s => s.ProductId == product.Id && s.LocationId == from.Id && s.Lot == lot);
        var available = line?.Quantity ?? 0;
        if (available < quantity)
        {
            throw new ApiException(
                HttpStatusCode.Conflict,
                Text.Format("No hay stock suficiente de {0} en {1}: hay {2:0.##} y se piden {3:0.##}.", product.Sku, from.Code, available, quantity));
        }

        line!.Quantity -= quantity;
    }

    private StockLine Line(Guid productId, Guid locationId, string? lot)
    {
        var line = _stock.FirstOrDefault(s => s.ProductId == productId && s.LocationId == locationId && s.Lot == lot);
        if (line is null)
        {
            line = new StockLine(productId, locationId, lot, 0);
            _stock.Add(line);
        }

        return line;
    }

    // The same history as the API's seed: one receipt half put away and "ENTRADA2" still on the dock.
    private void SeedMovements()
    {
        var now = _time.GetUtcNow();
        var first = Receive(
            new ReceiptInput { Code = "ENT-0001", Reference = "Pedido proveedor 4512", Lines = [Received(1, "L2026-10B", 48)] },
            "Javier Ruiz", now.AddHours(-26));
        PutAway(
            first, new PutAwayInput { ProductId = DemoData.ProductId(1), Lot = "L2026-10B", ToLocationId = DemoData.LocationId(5), Quantity = 24 },
            "Javier Ruiz", now.AddHours(-20));
        Apply(Seed(MovementType.Transfer, 1, 5, 3, "L2026-09A", 12, "Reposición picking"), "Javier Ruiz", now.AddHours(-8));
        Apply(Seed(MovementType.Shipment, 3, 4, null, null, 4, "Pedido cliente 10233"), "Javier Ruiz", now.AddHours(-5));
        Receive(
            new ReceiptInput
            {
                Code = "ENTRADA2",
                Reference = "Albarán 7781 · Suministros Norte",
                Lines = [Received(3, null, 20), Received(6, "G-4502", 10), Received(5, null, 10)],
            },
            "Marta Gil", now.AddHours(-3));
        Apply(Seed(MovementType.Adjustment, 4, null, 8, null, -2, "Recuento: rollos dañados"), "Lucía Martín", now.AddHours(-2));
    }

    private static ReceiptLineInput Received(int product, string? lot, decimal quantity) =>
        new() { ProductId = DemoData.ProductId(product), Lot = lot, Quantity = quantity };

    private static MovementInput Seed(MovementType type, int product, int? from, int? to, string? lot, decimal quantity, string reason) => new()
    {
        Type = type,
        ProductId = DemoData.ProductId(product),
        FromLocationId = from is { } f ? DemoData.LocationId(f) : null,
        ToLocationId = to is { } t ? DemoData.LocationId(t) : null,
        Lot = lot,
        Quantity = quantity,
        Reason = reason,
    };

    private StockItem ToStockItem(StockLine line)
    {
        var product = _products.First(p => p.Id == line.ProductId);
        var location = _locations.First(l => l.Id == line.LocationId);
        return new StockItem(product.Id, product.Sku, product.Name, location.Id, location.Code, line.Lot, line.Quantity);
    }
}
