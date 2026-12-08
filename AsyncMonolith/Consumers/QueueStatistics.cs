using AsyncMonolith.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace AsyncMonolith.Consumers;

/// <summary>
///     A snapshot of the message tables, for health checks and dashboards.
/// </summary>
/// <param name="Available">Messages that are due now and waiting for a processor.</param>
/// <param name="Waiting">Messages that are not yet due: delayed, waiting to retry, or leased by a processor.</param>
/// <param name="OldestAvailableAgeSeconds">
///     How long the longest-waiting due message has been due, in seconds, or 0 when none are due. A value that
///     keeps growing means processors are stuck or falling behind.
/// </param>
/// <param name="Poisoned">Messages that failed every attempt.</param>
/// <param name="Schedules">Recurring schedules.</param>
public sealed record QueueStatistics(
    int Available,
    int Waiting,
    long OldestAvailableAgeSeconds,
    int Poisoned,
    int Schedules);

/// <summary>
///     Reads <see cref="QueueStatistics" />.
/// </summary>
public interface IQueueStatisticsService
{
    /// <summary>Reads the current queue statistics.</summary>
    /// <remarks>
    ///     Counting reads every row of consumer_messages, so the cost grows with the queue. Behind a health check
    ///     that is probed often, cache the result for a few seconds.
    /// </remarks>
    Task<QueueStatistics> Read(CancellationToken cancellationToken = default);
}

/// <summary>
///     Entity Framework implementation of <see cref="IQueueStatisticsService" />.
/// </summary>
/// <typeparam name="T">The DbContext containing the AsyncMonolith tables.</typeparam>
internal sealed class QueueStatisticsService<T> : IQueueStatisticsService where T : DbContext
{
    private readonly T _dbContext;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="QueueStatisticsService{T}" /> class.</summary>
    public QueueStatisticsService(T dbContext, TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public async Task<QueueStatistics> Read(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();

        // One scan of consumer_messages for all three figures, so they come from the same snapshot.
        var messages = await _dbContext.Set<ConsumerMessage>().AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Available = g.Sum(m => m.AvailableAfter <= now ? 1 : 0),
                Total = g.Count(),
                Oldest = g.Min(m => m.AvailableAfter <= now ? (long?)m.AvailableAfter : null)
            })
            .FirstOrDefaultAsync(cancellationToken);
        var available = messages?.Available ?? 0;
        var waiting = (messages?.Total ?? 0) - available;
        var oldest = messages?.Oldest;

        var poisoned = await _dbContext.Set<PoisonedMessage>().CountAsync(cancellationToken);
        var schedules = await _dbContext.Set<ScheduledMessage>().CountAsync(cancellationToken);

        return new QueueStatistics(available, waiting, oldest is null ? 0 : now - oldest.Value, poisoned, schedules);
    }
}
