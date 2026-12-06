namespace Example.Api.Orders;

public enum OrderStatus
{
    /// <summary>Placed and waiting for payment.</summary>
    AwaitingPayment,

    /// <summary>Paid; the warehouse has been asked to ship it.</summary>
    Paid,

    /// <summary>Not paid before the payment deadline.</summary>
    Cancelled
}

public sealed class Order
{
    public Guid Id { get; set; }
    public required string CustomerEmail { get; set; }
    public required decimal Total { get; set; }
    public OrderStatus Status { get; set; }
    public DateTimeOffset PlacedAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }

    /// <summary>Set once the warehouse has accepted the shipment, so a retried message doesn't ship twice.</summary>
    public string? ShipmentReference { get; set; }

    public List<OrderLine> Lines { get; set; } = [];
}

public sealed class OrderLine
{
    public int Id { get; set; }
    public Guid OrderId { get; set; }
    public required string Sku { get; set; }
    public required int Quantity { get; set; }
    public required decimal UnitPrice { get; set; }
}

/// <summary>
///     A record of each email sent, keyed so a consumer that runs twice (delivery is at least once) can tell it
///     already sent one.
/// </summary>
public sealed class SentEmail
{
    public required string Key { get; set; }
    public required string To { get; set; }
    public required string Subject { get; set; }
    public DateTimeOffset SentAt { get; set; }
}
