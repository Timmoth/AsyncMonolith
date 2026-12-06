using AsyncMonolith.Producers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Example.Api.Orders;

public sealed record PlaceOrderRequest(string CustomerEmail, IReadOnlyList<PlaceOrderLine> Lines);

public sealed record PlaceOrderLine(string Sku, int Quantity, decimal UnitPrice);

[ApiController]
[Route("api/orders")]
public sealed class OrdersController(
    ApplicationDbContext dbContext,
    IProducerService producer,
    TimeProvider timeProvider,
    IConfiguration configuration) : ControllerBase
{
    /// <summary>
    ///     Places an order. The order and its messages are saved in one transaction: if saving fails, no email
    ///     is sent and no deadline is set; if it succeeds, they are guaranteed to happen.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Place(PlaceOrderRequest request, CancellationToken cancellationToken)
    {
        if (request.Lines.Count == 0 || request.Lines.Any(l => l.Quantity <= 0 || l.UnitPrice < 0))
        {
            return BadRequest("An order needs at least one line, with a positive quantity.");
        }

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerEmail = request.CustomerEmail,
            Total = request.Lines.Sum(l => l.Quantity * l.UnitPrice),
            Status = OrderStatus.AwaitingPayment,
            PlacedAt = timeProvider.GetUtcNow(),
            Lines = request.Lines
                .Select(l => new OrderLine { Sku = l.Sku, Quantity = l.Quantity, UnitPrice = l.UnitPrice })
                .ToList()
        };
        dbContext.Orders.Add(order);

        await producer.Produce(new OrderPlaced { OrderId = order.Id }, cancellationToken: cancellationToken);
        var paymentWindow = configuration.GetValue("Orders:PaymentWindow", TimeSpan.FromMinutes(15));
        await producer.Produce(new PaymentDeadlineReached { OrderId = order.Id }, delay: paymentWindow,
            cancellationToken: cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = order.Id }, OrderView.From(order));
    }

    /// <summary>Records a payment, for example from a payment provider's webhook.</summary>
    [HttpPost("{id:guid}/pay")]
    public async Task<IActionResult> Pay(Guid id, CancellationToken cancellationToken)
    {
        var order = await dbContext.Orders.Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (order is null)
        {
            return NotFound();
        }

        switch (order.Status)
        {
            case OrderStatus.Paid:
                // Webhooks are retried too: paying twice is not an error.
                return Ok(OrderView.From(order));
            case OrderStatus.Cancelled:
                return Conflict("The order was cancelled because it wasn't paid in time.");
        }

        order.Status = OrderStatus.Paid;
        order.PaidAt = timeProvider.GetUtcNow();
        // The deduplication key stops a second OrderPaid being produced while the first is still pending.
        await producer.Produce(new OrderPaid { OrderId = order.Id }, deduplicationKey: $"order-paid:{order.Id}",
            cancellationToken: cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);
        return Ok(OrderView.From(order));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var order = await dbContext.Orders.AsNoTracking().Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);
        return order is null ? NotFound() : Ok(OrderView.From(order));
    }
}

public sealed record OrderView(
    Guid Id,
    string CustomerEmail,
    decimal Total,
    string Status,
    DateTimeOffset PlacedAt,
    DateTimeOffset? PaidAt,
    string? ShipmentReference)
{
    public static OrderView From(Order order) => new(order.Id, order.CustomerEmail, order.Total,
        order.Status.ToString(), order.PlacedAt, order.PaidAt, order.ShipmentReference);
}
