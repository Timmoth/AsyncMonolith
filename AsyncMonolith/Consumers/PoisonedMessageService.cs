using Microsoft.EntityFrameworkCore;

namespace AsyncMonolith.Consumers;

/// <summary>
///     Inspects, retries and deletes poisoned messages: messages that failed every attempt.
///     Changes are saved immediately.
/// </summary>
public interface IPoisonedMessageService
{
    /// <summary>Counts poisoned messages.</summary>
    Task<int> Count(CancellationToken cancellationToken = default);

    /// <summary>Lists poisoned messages, most recently created first.</summary>
    /// <param name="skip">How many to skip, for paging.</param>
    /// <param name="take">How many to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="skip" /> is negative, or <paramref name="take" /> is not positive.
    /// </exception>
    Task<IReadOnlyList<PoisonedMessageInfo>> List(int skip = 0, int take = 50,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Moves a poisoned message back to the queue with its attempts reset, available immediately.
    /// </summary>
    /// <remarks>
    ///     If a message with the same deduplication key is already pending for the same consumer (it was produced
    ///     again after this one was poisoned), the pending message supersedes this one: the poisoned message is
    ///     deleted instead of being queued a second time.
    /// </remarks>
    /// <returns>False if no poisoned message has that id.</returns>
    Task<bool> Retry(string id, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Moves every poisoned message back to the queue, a batch at a time. Poisoned messages superseded by a
    ///     pending message with the same deduplication key and consumer (or by a newer poisoned one) are deleted
    ///     instead, as in <see cref="Retry" />.
    /// </summary>
    /// <returns>The number of messages moved back to the queue, not counting superseded ones.</returns>
    Task<int> RetryAll(CancellationToken cancellationToken = default);

    /// <summary>Deletes a poisoned message.</summary>
    /// <returns>False if no poisoned message has that id.</returns>
    Task<bool> Delete(string id, CancellationToken cancellationToken = default);
}

/// <summary>
///     A poisoned message, as returned by <see cref="IPoisonedMessageService.List" />.
/// </summary>
public sealed record PoisonedMessageInfo
{
    /// <summary>The message id.</summary>
    public required string Id { get; init; }

    /// <summary>The stored name of the consumer that failed.</summary>
    public required string ConsumerName { get; init; }

    /// <summary>The stored name of the payload.</summary>
    public required string PayloadName { get; init; }

    /// <summary>The payload as JSON.</summary>
    public required string Payload { get; init; }

    /// <summary>The deduplication key the message was produced with (or the generated one).</summary>
    public required string DeduplicationKey { get; init; }

    /// <summary>How many attempts were made.</summary>
    public required int Attempts { get; init; }

    /// <summary>When the message was produced.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the message last became due before its final attempt.</summary>
    public required DateTimeOffset LastDueAt { get; init; }

    /// <summary>The error from the final attempt, if one was recorded.</summary>
    public string? LastError { get; init; }

    /// <summary>The trace id of the activity that produced the message, if any.</summary>
    public string? TraceId { get; init; }
}

/// <summary>
///     Entity Framework implementation of <see cref="IPoisonedMessageService" />.
/// </summary>
/// <typeparam name="T">The DbContext containing the AsyncMonolith tables.</typeparam>
internal sealed class PoisonedMessageService<T> : IPoisonedMessageService where T : DbContext
{
    private readonly T _dbContext;
    private readonly TimeProvider _timeProvider;
    private readonly ConsumerRegistry _consumerRegistry;

    /// <summary>Initializes a new instance of the <see cref="PoisonedMessageService{T}" /> class.</summary>
    public PoisonedMessageService(T dbContext, TimeProvider timeProvider, ConsumerRegistry consumerRegistry)
    {
        _consumerRegistry = consumerRegistry;
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public Task<int> Count(CancellationToken cancellationToken = default) =>
        _dbContext.Set<PoisonedMessage>().CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PoisonedMessageInfo>> List(int skip = 0, int take = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);

        return await _dbContext.Set<PoisonedMessage>()
            .AsNoTracking()
            .OrderByDescending(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Skip(skip)
            .Take(take)
            .Select(m => new PoisonedMessageInfo
            {
                Id = m.Id,
                ConsumerName = m.ConsumerType,
                PayloadName = m.PayloadType,
                Payload = m.Payload,
                DeduplicationKey = m.DeduplicationKey,
                Attempts = m.Attempts,
                CreatedAt = DateTimeOffset.FromUnixTimeSeconds(m.CreatedAt),
                LastDueAt = DateTimeOffset.FromUnixTimeSeconds(m.AvailableAfter),
                LastError = m.LastError,
                TraceId = m.TraceId
            })
            .ToListAsync(cancellationToken);
    }

    /// <summary>How many poisoned messages <see cref="RetryAll" /> loads and requeues at a time.</summary>
    internal const int RetryBatchSize = 500;

    /// <inheritdoc />
    public async Task<bool> Retry(string id, CancellationToken cancellationToken = default)
    {
        var poisoned = await _dbContext.Set<PoisonedMessage>().FirstOrDefaultAsync(m => m.Id == id, cancellationToken);
        if (poisoned is null)
        {
            return false;
        }

        await RequeueBatch([poisoned], cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<int> RetryAll(CancellationToken cancellationToken = default)
    {
        var requeued = 0;
        while (true)
        {
            // Every message in a batch leaves the poisoned table (requeued or superseded), so each query
            // returns the next batch. Newest first, so the newest of several poisoned duplicates is the one kept.
            var batch = await _dbContext.Set<PoisonedMessage>()
                .OrderByDescending(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Take(RetryBatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
            {
                return requeued;
            }

            requeued += await RequeueBatch(batch, cancellationToken);
        }
    }

    /// <summary>
    ///     Requeues poisoned messages in one save, deleting those superseded by a pending message with the same
    ///     deduplication key and consumer (the unique index would reject them). Stops tracking them afterwards.
    /// </summary>
    /// <returns>The number requeued.</returns>
    private async Task<int> RequeueBatch(List<PoisonedMessage> batch, CancellationToken cancellationToken)
    {
        var keys = batch.Select(m => m.DeduplicationKey).Distinct().ToList();
        var taken = (await _dbContext.Set<ConsumerMessage>()
                .AsNoTracking()
                .Where(m => keys.Contains(m.DeduplicationKey))
                .Select(m => new { m.DeduplicationKey, m.ConsumerType })
                .ToListAsync(cancellationToken))
            .Select(m => (m.DeduplicationKey, m.ConsumerType))
            .ToHashSet();

        var added = new List<ConsumerMessage>(batch.Count);
        foreach (var poisoned in batch)
        {
            _dbContext.Set<PoisonedMessage>().Remove(poisoned);
            if (taken.Add((poisoned.DeduplicationKey, poisoned.ConsumerType)))
            {
                added.Add(Requeue(poisoned));
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        // Keep memory flat across batches without clearing anything else the caller's context is tracking.
        foreach (var message in added)
        {
            _dbContext.Entry(message).State = EntityState.Detached;
        }

        return added.Count;
    }

    /// <inheritdoc />
    public async Task<bool> Delete(string id, CancellationToken cancellationToken = default) =>
        await _dbContext.Set<PoisonedMessage>().Where(m => m.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    private ConsumerMessage Requeue(PoisonedMessage poisoned)
    {
        var message = new ConsumerMessage
        {
            Id = poisoned.Id,
            CreatedAt = poisoned.CreatedAt,
            AvailableAfter = _timeProvider.GetUtcNow().ToUnixTimeSeconds(),
            Attempts = 0,
            ConsumerType = poisoned.ConsumerType,
            // The consumer may have moved rail since the message was produced.
            RailId = _consumerRegistry.ConsumerTypeDictionary.ContainsKey(poisoned.ConsumerType)
                ? _consumerRegistry.ResolveConsumerRailId(poisoned.ConsumerType)
                : poisoned.RailId,
            PayloadType = poisoned.PayloadType,
            Payload = poisoned.Payload,
            DeduplicationKey = poisoned.DeduplicationKey,
            TraceId = poisoned.TraceId,
            SpanId = poisoned.SpanId,
            LastError = poisoned.LastError
        };
        _dbContext.Set<ConsumerMessage>().Add(message);
        return message;
    }
}
