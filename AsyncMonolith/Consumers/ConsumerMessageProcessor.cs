using System.Diagnostics;
using AsyncMonolith.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AsyncMonolith.Consumers;

/// <summary>
///     Background service which fetches and processes batches of consumer messages.
/// </summary>
/// <typeparam name="T">The type of the DbContext.</typeparam>
internal sealed class ConsumerMessageProcessor<T> : BackgroundService where T : DbContext
{
    internal ConsumerMessageStore<T> Store { get; }
    private readonly ConsumerRegistry _consumerRegistry;
    private readonly ILogger<ConsumerMessageProcessor<T>> _logger;
    private readonly IOptions<AsyncMonolithOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly AsyncMonolithMetrics _metrics;

    private int _railId;

    private readonly ConsumerExecutor _executor;
    private readonly AbandonedConsumerTracker _abandoned;
    /// <summary>
    ///     Initializes a new instance of the <see cref="ConsumerMessageProcessor{T}" /> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="consumerRegistry">The consumer registry.</param>
    /// <param name="options">The options.</param>
    /// <param name="scopeFactory">The service scope factory.</param>
    /// <param name="consumerMessageFetcher">The consumer message fetcher.</param>
    /// <param name="metrics">The metrics.</param>
    public ConsumerMessageProcessor(ILogger<ConsumerMessageProcessor<T>> logger,
        TimeProvider timeProvider,
        ConsumerRegistry consumerRegistry,
        IOptions<AsyncMonolithOptions> options,
        IServiceScopeFactory scopeFactory,
        IConsumerMessageFetcher consumerMessageFetcher, AsyncMonolithMetrics metrics)
    {
        _logger = logger;
        _timeProvider = timeProvider;
        _consumerRegistry = consumerRegistry;
        _options = options;
        Store = new ConsumerMessageStore<T>(scopeFactory, consumerRegistry, timeProvider, consumerMessageFetcher, options);
        _metrics = metrics;
        _executor = new ConsumerExecutor(consumerRegistry, scopeFactory, options, logger);
        _abandoned = new AbandonedConsumerTracker(logger, metrics);
    }

    /// <summary>
    /// Sets the rail id of this consumer message processor
    /// </summary>
    /// <param name="railId"></param>
    public void SetRailId(int railId)
    {
        _railId = railId;
    }

    /// <summary>
    ///     Asynchronously fetches batches of messages before processing them.
    /// </summary>
    /// <param name="stoppingToken">The cancellation token to stop the execution.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consecutiveFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;
            try
            {
                processed = await ProcessBatch(stoppingToken);
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Back off while batches keep failing (for example while the database is unavailable).
                consecutiveFailures++;
                _logger.ConsumerBatchFailed(ex);
            }

            var delay = ProcessorPolling.NextDelay(_options.Value, processed, consecutiveFailures);
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, _timeProvider, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    ///     Stops processing, then waits (within the host's shutdown timeout) for abandoned consumers still running,
    ///     so their outcomes are recorded before the host's services are disposed.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            await WaitForAbandoned().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Out of time: their messages become available again when their leases expire.
        }
    }

    /// <summary>Completes once every currently abandoned consumer has finished and its outcome is recorded.</summary>
    internal Task WaitForAbandoned() => _abandoned.WaitForCompletion();

    /// <summary>
    ///     Claims and processes the next batch of consumer messages.
    /// </summary>
    /// <remarks>
    ///     Messages are claimed in one short transaction: each is leased by moving its AvailableAfter past
    ///     the consumer timeout, and the attempt is counted. Consumers then run outside any transaction, so
    ///     they can write to the database freely (SQLite allows only one writer at a time). Each message is
    ///     then completed in its own short write, guarded by its lease.
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token to stop the execution.</param>
    /// <returns>The number of messages processed successfully.</returns>
    internal async Task<int> ProcessBatch(CancellationToken cancellationToken)
    {
        if (AtAbandonedLimit())
        {
            return 0;
        }

        var messages = await ClaimBatch(cancellationToken);
        if (messages.Count == 0)
        {
            return 0;
        }

        var tasks = new List<Task<int>>();
        foreach (var group in messages.GroupBy(m => m.Message.ConsumerType))
        {
            var executionMode = _consumerRegistry.ResolveConsumerExecutionMode(group.Key);
            tasks.Add(executionMode == ConsumerExecutionMode.Parallel
                ? ProcessParallel(group, cancellationToken)
                : Task.Run(() => ProcessSequential(group, cancellationToken), CancellationToken.None));
        }

        return (await Task.WhenAll(tasks)).Sum();
    }

    private async Task<int> ProcessSequential(IEnumerable<ClaimedMessage> group, CancellationToken cancellationToken)
    {
        var consumed = 0;
        var first = true;
        foreach (var claim in group)
        {
            // Renew queued leases before starting. During shutdown ProcessAndComplete releases the claims.
            var renewLease = !first && !cancellationToken.IsCancellationRequested;
            first = false;
            if (renewLease && !await Store.RenewLease(claim, CancellationToken.None))
            {
                RecordOutcome(claim, MessageOutcome.LeaseLost, TimeSpan.Zero);
                continue;
            }

            if (await ProcessAndComplete(claim, cancellationToken))
            {
                consumed++;
            }
        }

        return consumed;
    }

    /// <summary>
    ///     True when this rail has as many abandoned consumers still running as
    ///     <see cref="AsyncMonolithOptions.MaxAbandonedConsumersPerRail" /> allows. The rail then claims nothing until
    ///     one finishes, so a consumer that hangs can't pile up stuck runs (each holding its scope and DbContext).
    /// </summary>
    internal bool AtAbandonedLimit() => _abandoned.AtLimit(_railId, _options.Value.GetMaxAbandonedConsumersPerRail());

    internal async Task<List<ClaimedMessage>> ClaimBatch(CancellationToken cancellationToken)
    {
        var claims = await Store.ClaimBatch(_railId, cancellationToken);
        foreach (var claim in claims)
        {
            _metrics.Lag.Record(Math.Max(0, claim.ClaimedAt - claim.DueAt),
                new KeyValuePair<string, object?>("consumer_type", claim.Message.ConsumerType));
        }

        return claims;
    }

    private async Task<int> ProcessParallel(IEnumerable<ClaimedMessage> group, CancellationToken cancellationToken) =>
        (await Task.WhenAll(group.Select(m => ProcessAndComplete(m, cancellationToken)))).Count(consumed => consumed);

    private async Task<bool> ProcessAndComplete(ClaimedMessage claimed, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        ConsumeResult result;
        if (claimed.Exhausted)
        {
            _logger.ConsumerMessageNeverCompleted(claimed.Message.ConsumerType, claimed.Message.Id,
                claimed.Message.Attempts);
            result = ConsumeResult.Failure(
                $"Processing did not complete after {claimed.Message.Attempts} attempts: the processor stopped " +
                "or crashed, or the outcome could not be saved, before the lease expired.");
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            // Stopping: don't start it (for example the rest of a sequential group). It is released below.
            result = ConsumeResult.Stopped;
        }
        else
        {
            result = await _executor.Process(claimed.Message, cancellationToken);
        }

        if (result.Abandoned is { } stillRunning)
        {
            // Don't move on to a retry while this run may still be going: the message stays leased, and its
            // outcome is recorded once the abandoned consumer actually stops. The rail carries on meanwhile.
            TrackAbandoned(claimed, result.Error!, stillRunning, started);
            return false;
        }

        var duration = Stopwatch.GetElapsedTime(started);

        // Record the outcome even when stopping, so the message isn't left waiting for its lease to expire.
        var outcome = result.WasStopped
            ? await Store.Release(claimed, CancellationToken.None)
            : await Store.Complete(claimed, !result.Failed, CancellationToken.None, result.Error);
        RecordOutcome(claimed, outcome, duration);
        return outcome == MessageOutcome.Consumed;
    }

    private void RecordOutcome(ClaimedMessage claimed, MessageOutcome outcome, TimeSpan duration)
    {
        if (outcome == MessageOutcome.LeaseLost)
        {
            _logger.LeaseLost(claimed.Message.ConsumerType, claimed.Message.Id);
        }

        if (outcome == MessageOutcome.Released)
        {
            _logger.ConsumerMessageReleased(claimed.Message.ConsumerType, claimed.Message.Id);
        }

        _metrics.RecordOutcome(claimed.Message.ConsumerType, outcome, duration);
    }

    internal void TrackAbandoned(ClaimedMessage claimed, string error, Task stillRunning, long started) =>
        _abandoned.Track(claimed.Message.ConsumerType, stillRunning, async () =>
        {
            var outcome = await Store.Complete(claimed, false, CancellationToken.None, error);
            RecordOutcome(claimed, outcome, Stopwatch.GetElapsedTime(started));
        });

}
