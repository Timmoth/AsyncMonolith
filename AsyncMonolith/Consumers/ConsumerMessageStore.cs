using AsyncMonolith.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AsyncMonolith.Consumers;

/// <summary>
///     Claims, leases and retires consumer messages, guarding every write with the message's lease.
/// </summary>
/// <remarks>
///     All writes run in short transactions and are conditional on the message still being held by this processor
///     (its <see cref="ConsumerMessage.AvailableAfter" /> matches the lease it was given). A stale write that matches
///     zero rows means another processor took the lease, and the store reports <see cref="MessageOutcome.LeaseLost" />.
///     User code never runs inside a claim transaction.
/// </remarks>
/// <typeparam name="T">The type of the DbContext.</typeparam>
internal sealed class ConsumerMessageStore<T> where T : DbContext
{
    private readonly IConsumerMessageFetcher _consumerMessageFetcher;
    private readonly ConsumerRegistry _consumerRegistry;
    private readonly AsyncMonolithOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IServiceScopeFactory _scopeFactory;

    public ConsumerMessageStore(
        IConsumerMessageFetcher consumerMessageFetcher,
        ConsumerRegistry consumerRegistry,
        IOptions<AsyncMonolithOptions> options,
        TimeProvider timeProvider,
        IServiceScopeFactory scopeFactory)
    {
        _consumerMessageFetcher = consumerMessageFetcher;
        _consumerRegistry = consumerRegistry;
        _options = options.Value;
        _timeProvider = timeProvider;
        _scopeFactory = scopeFactory;
    }

    /// <summary>
    ///     Fetches the next batch for <paramref name="railId" /> and leases it in one short transaction.
    /// </summary>
    /// <param name="railId">The message rail to claim from.</param>
    /// <param name="currentTime">The current time as unix timestamp seconds, shared with the caller.</param>
    /// <param name="cancellationToken">The cancellation token to stop the execution.</param>
    /// <returns>The claimed messages, with their attempt counted and their lease in <see cref="ConsumerMessage.AvailableAfter" />.</returns>
    public async Task<List<ClaimedMessage>> ClaimBatch(int railId, long currentTime,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var messages = await _consumerMessageFetcher.Fetch(dbContext.Set<ConsumerMessage>(), currentTime, railId,
            cancellationToken);
        if (messages.Count == 0)
        {
            return [];
        }

        // Claim each message only if it is unchanged since it was read. Another processor (in this app or another
        // instance) that claimed it first has changed its attempts and due time, so the update matches nothing.
        var claimed = new List<ClaimedMessage>(messages.Count);
        var queuedBehind = new Dictionary<string, int>();
        foreach (var message in messages)
        {
            var dueAt = message.AvailableAfter;
            var attempts = message.Attempts;
            var leaseUntil = currentTime + LeaseSeconds(message, QueuePosition(message, queuedBehind));

            // Every attempt was already used, but none recorded an outcome: the processor crashed or stopped, or
            // the outcome couldn't be saved. Claim it without another attempt so it is poisoned, not run again.
            var exhausted = attempts >= _consumerRegistry.ResolveConsumerMaxAttempts(message);
            var nextAttempts = exhausted ? attempts : attempts + 1;

            var updated = await dbContext.Set<ConsumerMessage>()
                .Where(m => m.Id == message.Id && m.AvailableAfter == dueAt && m.Attempts == attempts)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Attempts, nextAttempts)
                    .SetProperty(m => m.AvailableAfter, leaseUntil), cancellationToken);
            if (updated == 0)
            {
                continue;
            }

            message.Attempts = nextAttempts;
            message.AvailableAfter = leaseUntil;
            claimed.Add(new ClaimedMessage(message, dueAt, exhausted));
        }

        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    /// <summary>
    ///     Renews a claimed message's lease from now, if it still holds it.
    /// </summary>
    /// <returns>False if another processor has claimed the message since.</returns>
    public async Task<bool> RenewLease(ClaimedMessage claimed, CancellationToken cancellationToken)
    {
        var message = claimed.Message;
        var heldUntil = message.AvailableAfter;
        var leaseUntil = _timeProvider.GetUtcNow().ToUnixTimeSeconds() + LeaseSeconds(message, 0);

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var updated = await dbContext.Set<ConsumerMessage>()
            .Where(m => m.Id == message.Id && m.AvailableAfter == heldUntil)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.AvailableAfter, leaseUntil), cancellationToken);
        if (updated == 0)
        {
            return false;
        }

        message.AvailableAfter = leaseUntil;
        return true;
    }

    /// <summary>
    ///     Gives a claimed message back because the processor is stopping, not because it failed: the attempt
    ///     isn't counted, and it is due again at once, for this or another instance.
    /// </summary>
    public async Task<MessageOutcome> Release(ClaimedMessage claimed, CancellationToken cancellationToken)
    {
        var message = claimed.Message;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var released = await dbContext.Set<ConsumerMessage>()
            .Where(m => m.Id == message.Id && m.AvailableAfter == message.AvailableAfter)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.AvailableAfter, claimed.DueAt)
                .SetProperty(m => m.Attempts, m => m.Attempts - 1), cancellationToken);
        return released == 0 ? MessageOutcome.LeaseLost : MessageOutcome.Released;
    }

    /// <summary>
    ///     Records the outcome of a claimed message: removes it on success, otherwise schedules a retry or
    ///     moves it to the poisoned messages. Does nothing if the lease has since been taken over.
    /// </summary>
    public async Task<MessageOutcome> Complete(ClaimedMessage claimed, bool success,
        CancellationToken cancellationToken, string? error = null)
    {
        var message = claimed.Message;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var leased = dbContext.Set<ConsumerMessage>()
            .Where(m => m.Id == message.Id && m.AvailableAfter == message.AvailableAfter);

        if (success)
        {
            return await leased.ExecuteDeleteAsync(cancellationToken) == 0
                ? MessageOutcome.LeaseLost
                : MessageOutcome.Consumed;
        }

        if (message.Attempts < _consumerRegistry.ResolveConsumerMaxAttempts(message))
        {
            var retryAt = _timeProvider.GetUtcNow().ToUnixTimeSeconds() +
                          (long)_options.GetRetryDelay(message.Attempts).TotalSeconds;
            var updated = await leased.ExecuteUpdateAsync(s => s
                .SetProperty(m => m.AvailableAfter, retryAt)
                .SetProperty(m => m.LastError, error), cancellationToken);
            return updated == 0 ? MessageOutcome.LeaseLost : MessageOutcome.Retrying;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (await leased.ExecuteDeleteAsync(cancellationToken) == 0)
        {
            return MessageOutcome.LeaseLost;
        }

        dbContext.Set<PoisonedMessage>().Add(new PoisonedMessage
        {
            Id = message.Id,
            Attempts = message.Attempts,
            AvailableAfter = claimed.DueAt,
            ConsumerType = message.ConsumerType,
            CreatedAt = message.CreatedAt,
            Payload = message.Payload,
            PayloadType = message.PayloadType,
            DeduplicationKey = message.DeduplicationKey,
            TraceId = message.TraceId,
            SpanId = message.SpanId,
            RailId = message.RailId,
            LastError = error
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return MessageOutcome.Poisoned;
    }

    /// <summary>How many messages of the same sequential consumer were claimed ahead of this one in the batch.</summary>
    private int QueuePosition(ConsumerMessage message, Dictionary<string, int> queuedBehind)
    {
        if (_consumerRegistry.ResolveConsumerExecutionMode(message.ConsumerType) != ConsumerExecutionMode.Sequential)
        {
            return 0;
        }

        var position = queuedBehind.GetValueOrDefault(message.ConsumerType);
        queuedBehind[message.ConsumerType] = position + 1;
        return position;
    }

    /// <summary>
    ///     The lease for a message with <paramref name="queuePosition" /> messages ahead of it: long enough for each
    ///     of them to time out and be abandoned, then for this one to run to its own timeout.
    /// </summary>
    private long LeaseSeconds(ConsumerMessage message, int queuePosition)
    {
        var timeout = _consumerRegistry.ResolveConsumerTimeout(message);
        return timeout + ConsumerMessageProcessor<T>.LeaseGracePeriodSeconds +
               (long)queuePosition * (timeout + (long)Math.Ceiling(ConsumerMessageProcessor<T>.AbandonGracePeriod.TotalSeconds));
    }
}
