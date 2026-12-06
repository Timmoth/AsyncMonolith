using AsyncMonolith.Consumers;

namespace Example.Api.Orders;

// Payloads carry ids, not copies of the order: consumers read the current state when they run, so a late or
// repeated message never acts on stale data.

/// <summary>Produced in the same transaction that saves a new order.</summary>
public sealed class OrderPlaced : IConsumerPayload
{
    public required Guid OrderId { get; init; }
}

/// <summary>Produced with a delay when an order is placed: the order is cancelled if it is still unpaid.</summary>
public sealed class PaymentDeadlineReached : IConsumerPayload
{
    public required Guid OrderId { get; init; }
}

/// <summary>Produced in the same transaction that marks an order as paid.</summary>
public sealed class OrderPaid : IConsumerPayload
{
    public required Guid OrderId { get; init; }
}

/// <summary>Produced by a daily schedule.</summary>
public sealed class DailySalesSummaryDue : IConsumerPayload
{
}
