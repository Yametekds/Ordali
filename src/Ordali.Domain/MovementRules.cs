namespace Ordali.Domain;

/// <summary>
/// Which locations and quantities each movement type needs. The API, the demo backend and
/// the forms share these rules so they always agree.
/// </summary>
public static class MovementRules
{
    public static bool NeedsFrom(MovementType type) => type is MovementType.Shipment or MovementType.Transfer;

    public static bool NeedsTo(MovementType type) => type is MovementType.Receipt or MovementType.Transfer or MovementType.Adjustment;

    /// <summary>
    /// Field errors keyed by property name. Messages are in Spanish; pass <paramref name="translate"/>
    /// to show them in another language.
    /// </summary>
    public static Dictionary<string, string[]> Validate(IMovementRequest input, Func<string, string>? translate = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        translate ??= static text => text;
        var errors = new Dictionary<string, string[]>();

        if (input.ProductId is null)
        {
            errors[nameof(IMovementRequest.ProductId)] = [translate("Elige un artículo.")];
        }

        if (NeedsFrom(input.Type) && input.FromLocationId is null)
        {
            errors[nameof(IMovementRequest.FromLocationId)] = [translate("Elige la ubicación de origen.")];
        }

        if (NeedsTo(input.Type) && input.ToLocationId is null)
        {
            errors[nameof(IMovementRequest.ToLocationId)] =
                [translate(input.Type == MovementType.Adjustment ? "Elige la ubicación." : "Elige la ubicación de destino.")];
        }

        if (input.Type == MovementType.Transfer && input.FromLocationId is not null && input.FromLocationId == input.ToLocationId)
        {
            errors[nameof(IMovementRequest.ToLocationId)] = [translate("El destino tiene que ser distinto del origen.")];
        }

        if (input.Type == MovementType.Adjustment ? input.Quantity == 0 : input.Quantity <= 0)
        {
            errors[nameof(IMovementRequest.Quantity)] =
                [translate(input.Type == MovementType.Adjustment ? "El ajuste no puede ser cero." : "La cantidad tiene que ser mayor que cero.")];
        }

        if (input.Type == MovementType.Adjustment && string.IsNullOrWhiteSpace(input.Reason))
        {
            errors[nameof(IMovementRequest.Reason)] = [translate("Indica el motivo del ajuste.")];
        }

        return errors;
    }
}
