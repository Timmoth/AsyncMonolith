using AsyncMonolith.Consumers;
using Microsoft.EntityFrameworkCore;

namespace Example.Api.Orders;

/// <summary>
///     Emails the customer when an order is placed. Records the email in the same database, keyed by order, so
///     if this runs twice it doesn't send twice.
/// </summary>
public sealed class SendOrderConfirmation(ApplicationDbContext dbContext, IEmailSender email, TimeProvider timeProvider)
    : IConsumer<OrderPlaced>
{
    public async Task Consume(OrderPlaced payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        var key = $"order-confirmation:{payload.OrderId}";
        if (await dbContext.SentEmails.AnyAsync(e => e.Key == key, cancellationToken))
        {
            return;
        }

        var order = await dbContext.Orders.FirstAsync(o => o.Id == payload.OrderId, cancellationToken);
        var subject = $"We've got your order ({order.Total:C})";
        await email.Send(order.CustomerEmail, subject, "Pay within 15 minutes to confirm it.", cancellationToken);

        // If the app stopped between sending and saving, the email would be sent again on retry. An email
        // provider that accepts an idempotency key (the key above) closes that gap.
        dbContext.SentEmails.Add(new SentEmail
        {
            Key = key, To = order.CustomerEmail, Subject = subject, SentAt = timeProvider.GetUtcNow()
        });
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>
///     Runs when the payment window closes, because <see cref="PaymentDeadlineReached" /> was produced with a delay.
///     It checks the order's current state, so it does nothing for orders that were paid in time.
/// </summary>
public sealed class CancelUnpaidOrder(ApplicationDbContext dbContext, IEmailSender email) : IConsumer<PaymentDeadlineReached>
{
    public async Task Consume(PaymentDeadlineReached payload, ConsumeContext context,
        CancellationToken cancellationToken)
    {
        var order = await dbContext.Orders.FirstOrDefaultAsync(o => o.Id == payload.OrderId, cancellationToken);
        if (order is not { Status: OrderStatus.AwaitingPayment })
        {
            return;
        }

        order.Status = OrderStatus.Cancelled;
        await dbContext.SaveChangesAsync(cancellationToken);
        await email.Send(order.CustomerEmail, "Your order was cancelled", "It wasn't paid in time.", cancellationToken);
    }
}

/// <summary>
///     Asks the warehouse to ship a paid order. A slow external call, so it has a longer timeout, and it runs on
///     its own rail so it doesn't hold up the quicker consumers. Fewer attempts: after 3 failures someone should
///     look at it (see the Poisoned Messages page).
/// </summary>
[ConsumerTimeout(30)]
[ConsumerAttempts(3)]
[ConsumerRailId(1)]
public sealed class RequestShipment(ApplicationDbContext dbContext, IWarehouseClient warehouse) : IConsumer<OrderPaid>
{
    public async Task Consume(OrderPaid payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        var order = await dbContext.Orders.Include(o => o.Lines)
            .FirstAsync(o => o.Id == payload.OrderId, cancellationToken);
        if (order.ShipmentReference is not null)
        {
            return;
        }

        order.ShipmentReference = await warehouse.RequestShipment(order.Id, order.Lines, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Emails a receipt once an order is paid. A second consumer of the same payload, run independently.</summary>
public sealed class SendReceipt(ApplicationDbContext dbContext, IEmailSender email, TimeProvider timeProvider)
    : IConsumer<OrderPaid>
{
    public async Task Consume(OrderPaid payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        var key = $"receipt:{payload.OrderId}";
        if (await dbContext.SentEmails.AnyAsync(e => e.Key == key, cancellationToken))
        {
            return;
        }

        var order = await dbContext.Orders.FirstAsync(o => o.Id == payload.OrderId, cancellationToken);
        var subject = $"Receipt for your order ({order.Total:C})";
        await email.Send(order.CustomerEmail, subject, "Thanks for your payment.", cancellationToken);
        dbContext.SentEmails.Add(new SentEmail
        {
            Key = key, To = order.CustomerEmail, Subject = subject, SentAt = timeProvider.GetUtcNow()
        });
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Logs the day's paid orders. Produced by a schedule registered at startup with EnsureSchedule.</summary>
public sealed class SendDailySalesSummary(
    ApplicationDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<SendDailySalesSummary> logger) : IConsumer<DailySalesSummaryDue>
{
    public async Task Consume(DailySalesSummaryDue payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        var since = timeProvider.GetUtcNow().AddDays(-1);
        var paid = await dbContext.Orders
            .Where(o => o.Status == OrderStatus.Paid && o.PaidAt >= since)
            .Select(o => o.Total)
            .ToListAsync(cancellationToken);
        var total = paid.Sum();
        logger.DailySales(paid.Count, total);
    }
}
