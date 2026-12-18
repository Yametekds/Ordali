namespace Ordali.Domain;

/// <summary>The fields of a movement that <see cref="MovementRules"/> checks.</summary>
public interface IMovementRequest
{
    MovementType Type { get; }

    Guid? ProductId { get; }

    Guid? FromLocationId { get; }

    Guid? ToLocationId { get; }

    decimal Quantity { get; }

    string? Reason { get; }
}
