namespace Example.Api.Orders;

/// <summary>Stands in for an email provider such as SendGrid or SES.</summary>
public interface IEmailSender
{
    Task Send(string recipient, string subject, string body, CancellationToken cancellationToken);
}

public sealed class LoggingEmailSender(ILogger<LoggingEmailSender> logger) : IEmailSender
{
    public Task Send(string recipient, string subject, string body, CancellationToken cancellationToken)
    {
        logger.EmailSent(recipient, subject);
        return Task.CompletedTask;
    }
}

/// <summary>Stands in for a warehouse or shipping API.</summary>
public interface IWarehouseClient
{
    /// <summary>Asks the warehouse to ship an order. Returns the warehouse's shipment reference.</summary>
    /// <remarks>
    ///     Real APIs usually accept an idempotency key: passing the order id means a retry after a timeout doesn't
    ///     create a second shipment.
    /// </remarks>
    Task<string> RequestShipment(Guid orderId, IReadOnlyList<OrderLine> lines, CancellationToken cancellationToken);
}

public sealed class FakeWarehouseClient(ILogger<FakeWarehouseClient> logger) : IWarehouseClient
{
    public async Task<string> RequestShipment(Guid orderId, IReadOnlyList<OrderLine> lines,
        CancellationToken cancellationToken)
    {
        // A slow external call: honour the token, so the consumer stops at its timeout.
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        logger.ShipmentRequested(orderId, lines.Count);
        return $"SHP-{orderId.ToString("N")[..8].ToUpperInvariant()}";
    }
}

internal static partial class OrdersLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Email to {Recipient}: {Subject}")]
    public static partial void EmailSent(this ILogger logger, string recipient, string subject);

    [LoggerMessage(Level = LogLevel.Information, Message = "Warehouse shipping order {OrderId} ({Lines} lines)")]
    public static partial void ShipmentRequested(this ILogger logger, Guid orderId, int lines);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sales in the last 24 hours: {Count} orders, {Total}")]
    public static partial void DailySales(this ILogger logger, int count, decimal total);
}
