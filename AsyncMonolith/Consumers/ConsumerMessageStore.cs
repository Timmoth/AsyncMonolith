using AsyncMonolith.Database;
using AsyncMonolith.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AsyncMonolith.Consumers;

internal sealed class ConsumerMessageStore<T>(IServiceScopeFactory scopeFactory, ConsumerRegistry consumerRegistry,
    TimeProvider timeProvider, IConsumerMessageFetcher consumerMessageFetcher, IOptions<AsyncMonolithOptions> options)
    where T : DbContext
{
    internal const int LeaseGracePeriodSeconds = 30;

    private static IQueryable<ConsumerMessage> Held(T db, ConsumerMessage claim) =>
        db.Set<ConsumerMessage>().Where(m => m.Id == claim.Id && m.AvailableAfter == claim.AvailableAfter
                                                 && m.Attempts == claim.Attempts);

    /// <summary>
    ///     Fetches the next batch for this rail and leases it in one short transaction.
    /// </summary>
    /// <returns>The claimed messages, with their attempt counted and their lease in AvailableAfter.</returns>
    internal async Task<List<ClaimedMessage>> ClaimBatch(int railId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var currentTime = await WorkerClock.Now(dbContext, timeProvider, options.Value.UseDatabaseClock, cancellationToken);
        var messages = await consumerMessageFetcher.Fetch(dbContext.Set<ConsumerMessage>(), currentTime, railId,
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
            var exhausted = attempts >= consumerRegistry.ResolveConsumerMaxAttempts(message);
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
            claimed.Add(new ClaimedMessage(message, dueAt, exhausted, currentTime));

        }

        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    /// <summary>
    ///     How many messages of the same sequential consumer were claimed ahead of this one in the batch, and so
    ///     run before it. Zero for parallel consumers, whose messages all start at once.
    /// </summary>
    private int QueuePosition(ConsumerMessage message, Dictionary<string, int> queuedBehind)
    {
        if (consumerRegistry.ResolveConsumerExecutionMode(message.ConsumerType) != ConsumerExecutionMode.Sequential)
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
    internal long LeaseSeconds(ConsumerMessage message, int queuePosition)
    {
        var timeout = consumerRegistry.ResolveConsumerTimeout(message);
        return timeout + LeaseGracePeriodSeconds +
               (long)queuePosition * (timeout + (long)Math.Ceiling(ConsumerExecutor.AbandonGracePeriod.TotalSeconds));
    }

    /// <summary>
    ///     Renews a claimed message's lease from now, if it still holds it. A message that waited behind others
    ///     in a sequential group would otherwise start with part of its lease already gone.
    /// </summary>
    /// <returns>False if another processor has claimed the message since.</returns>
    internal async Task<bool> RenewLease(ClaimedMessage claimed, CancellationToken cancellationToken)
    {
        var message = claimed.Message;

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var leaseUntil = await WorkerClock.Now(dbContext, timeProvider, options.Value.UseDatabaseClock, cancellationToken) + LeaseSeconds(message, 0);
        var updated = await Held(dbContext, message)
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
    internal async Task<MessageOutcome> Release(ClaimedMessage claimed, CancellationToken cancellationToken)
    {
        var message = claimed.Message;
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var released = await Held(dbContext, message)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.AvailableAfter, claimed.DueAt)
                .SetProperty(m => m.Attempts, m => m.Attempts - 1), cancellationToken);
        if (released == 0)
        {
            return MessageOutcome.LeaseLost;
        }

        return MessageOutcome.Released;
    }

    /// <summary>
    ///     Records the outcome of a claimed message: removes it on success, otherwise schedules a retry or
    ///     moves it to the poisoned messages. Does nothing if the lease has since been taken over.
    /// </summary>
    internal async Task<MessageOutcome> Complete(ClaimedMessage claimed, bool success,
        CancellationToken cancellationToken, string? error = null)
    {
        var message = claimed.Message;
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var leased = Held(dbContext, message);

        if (success)
        {
            return await leased.ExecuteDeleteAsync(cancellationToken) == 0
                ? MessageOutcome.LeaseLost
                : MessageOutcome.Consumed;
        }

        if (message.Attempts < consumerRegistry.ResolveConsumerMaxAttempts(message))
        {
            var retryAt = await WorkerClock.Now(dbContext, timeProvider, options.Value.UseDatabaseClock, cancellationToken) +
                          (long)options.Value.GetRetryDelay(message.Attempts).TotalSeconds;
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
}

/// <summary>
///     A message claimed by a processor: the message (attempt counted, lease in AvailableAfter) and the time it
///     became due before it was leased.
/// </summary>
/// <remarks>
///     <paramref name="Exhausted" /> marks a message that had already used every attempt without an outcome being
///     recorded. It is poisoned without running the consumer again.
/// </remarks>
internal sealed record ClaimedMessage(ConsumerMessage Message, long DueAt, bool Exhausted = false, long ClaimedAt = 0);
