using System.Collections.Concurrent;
using System.Diagnostics;
using AsyncMonolith.Database;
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
    private readonly IConsumerMessageFetcher _consumerMessageFetcher;
    private readonly ConsumerRegistry _consumerRegistry;
    private readonly ILogger<ConsumerMessageProcessor<T>> _logger;
    private readonly IOptions<AsyncMonolithOptions> _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly AsyncMonolithMetrics _metrics;

    private int _railId;

    /// <summary>
    ///     Consumers abandoned after their timeout that are still running, until they finish. Keyed per run, not per
    ///     message: a message whose lease runs out while its abandoned run continues can be claimed and abandoned again.
    /// </summary>
    private readonly ConcurrentDictionary<long, Task> _abandoned = new();

    private long _abandonedRuns;

    /// <summary>True while this rail has stopped claiming because too many abandoned consumers are running.</summary>
    private bool _paused;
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
        _scopeFactory = scopeFactory;
        _consumerMessageFetcher = consumerMessageFetcher;
        _metrics = metrics;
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
    internal Task WaitForAbandoned() => Task.WhenAll(_abandoned.Values);

    /// <summary>
    ///     Seconds a claimed message stays leased beyond its consumer timeout. If a processor stops before
    ///     finishing a message, the message becomes available again once the lease runs out.
    /// </summary>
    internal const int LeaseGracePeriodSeconds = 30;

    /// <summary>
    ///     How long after its timeout the processor keeps waiting for a consumer to stop before abandoning it.
    /// </summary>
    internal static readonly TimeSpan AbandonGracePeriod = TimeSpan.FromSeconds(2);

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

        var tasks = new List<Task<List<bool>>>();
        foreach (var consumerMessageGroup in messages.GroupBy(m => m.Message.ConsumerType))
        {
            var group = consumerMessageGroup.ToList();
            var executionMode = _consumerRegistry.ResolveConsumerExecutionMode(consumerMessageGroup.Key);

            if (executionMode == ConsumerExecutionMode.Parallel)
            {
                // Parallel: all messages in the group are processed concurrently. Awaited rather than continued
                // with the stopping token, so the batch never finishes while one of its consumers is still running.
                tasks.Add(ProcessParallel(group, cancellationToken));
            }
            else
            {
                // Sequential: one message at a time in order. Each message's lease is renewed just before it
                // starts, so a message queued behind slow ones still has its full timeout once it runs.
                tasks.Add(Task.Run(async () =>
                {
                    var results = new List<bool>();
                    for (var i = 0; i < group.Count; i++)
                    {
                        // Once stopping, the rest are released by ProcessAndComplete, so there's nothing to renew.
                        if (i > 0 && !cancellationToken.IsCancellationRequested &&
                            !await RenewLease(group[i], CancellationToken.None))
                        {
                            // Another processor claimed it after its lease ran out: it is that processor's now.
                            RecordOutcome(group[i], MessageOutcome.LeaseLost, TimeSpan.Zero);
                            results.Add(false);
                            continue;
                        }

                        results.Add(await ProcessAndComplete(group[i], cancellationToken));
                    }

                    return results;
                }, CancellationToken.None));
            }
        }

        return (await Task.WhenAll(tasks)).SelectMany(r => r).Count(success => success);
    }

    /// <summary>
    ///     True when this rail has as many abandoned consumers still running as
    ///     <see cref="AsyncMonolithOptions.MaxAbandonedConsumersPerRail" /> allows. The rail then claims nothing until
    ///     one finishes, so a consumer that hangs can't pile up stuck runs (each holding its scope and DbContext).
    /// </summary>
    internal bool AtAbandonedLimit()
    {
        var limit = _options.Value.GetMaxAbandonedConsumersPerRail();
        var running = _abandoned.Count;
        if (running >= limit)
        {
            if (!_paused)
            {
                _paused = true;
                _logger.RailPausedForAbandonedConsumers(_railId, running);
            }

            return true;
        }

        if (_paused)
        {
            _paused = false;
            _logger.RailResumed(_railId);
        }

        return false;
    }

    /// <summary>
    ///     Fetches the next batch for this rail and leases it in one short transaction.
    /// </summary>
    /// <returns>The claimed messages, with their attempt counted and their lease in AvailableAfter.</returns>
    internal async Task<List<ClaimedMessage>> ClaimBatch(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var currentTime = await WorkerClock.Now(dbContext, _timeProvider, _options.Value.UseDatabaseClock, cancellationToken);
        var messages = await _consumerMessageFetcher.Fetch(dbContext.Set<ConsumerMessage>(), currentTime, _railId,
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
            _metrics.Lag.Record(Math.Max(0, currentTime - dueAt),
                new KeyValuePair<string, object?>("consumer_type", message.ConsumerType));
        }

        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    private async Task<List<bool>> ProcessParallel(List<ClaimedMessage> group, CancellationToken cancellationToken) =>
        (await Task.WhenAll(group.Select(m => ProcessAndComplete(m, cancellationToken)))).ToList();

    /// <summary>
    ///     How many messages of the same sequential consumer were claimed ahead of this one in the batch, and so
    ///     run before it. Zero for parallel consumers, whose messages all start at once.
    /// </summary>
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
    internal long LeaseSeconds(ConsumerMessage message, int queuePosition)
    {
        var timeout = _consumerRegistry.ResolveConsumerTimeout(message);
        return timeout + LeaseGracePeriodSeconds +
               (long)queuePosition * (timeout + (long)Math.Ceiling(AbandonGracePeriod.TotalSeconds));
    }

    /// <summary>
    ///     Renews a claimed message's lease from now, if it still holds it. A message that waited behind others
    ///     in a sequential group would otherwise start with part of its lease already gone.
    /// </summary>
    /// <returns>False if another processor has claimed the message since.</returns>
    internal async Task<bool> RenewLease(ClaimedMessage claimed, CancellationToken cancellationToken)
    {
        var message = claimed.Message;
        var heldUntil = message.AvailableAfter;

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var leaseUntil = await WorkerClock.Now(dbContext, _timeProvider, _options.Value.UseDatabaseClock, cancellationToken) + LeaseSeconds(message, 0);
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
            result = await Process(claimed.Message, cancellationToken);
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
            ? await Release(claimed, CancellationToken.None)
            : await Complete(claimed, !result.Failed, CancellationToken.None, result.Error);
        RecordOutcome(claimed, outcome, duration);
        return outcome == MessageOutcome.Consumed;
    }

    private void RecordOutcome(ClaimedMessage claimed, MessageOutcome outcome, TimeSpan duration)
    {
        if (outcome == MessageOutcome.LeaseLost)
        {
            // Leases are times from this instance's clock: a lease lost to another instance usually means the
            // consumer outran its timeout, or the instances' clocks disagree.
            _logger.LeaseLost(claimed.Message.ConsumerType, claimed.Message.Id);
        }

        _metrics.RecordOutcome(claimed.Message.ConsumerType, outcome, duration);
    }

    internal void TrackAbandoned(ClaimedMessage claimed, string error, Task stillRunning, long started)
    {
        var message = claimed.Message;
        var consumer = new KeyValuePair<string, object?>("consumer_type", message.ConsumerType);
        _metrics.AbandonedRunning.Add(1, consumer);

        var run = Interlocked.Increment(ref _abandonedRuns);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _abandoned[run] = completion.Task;
        _ = CompleteWhenFinished();
        return;

        async Task CompleteWhenFinished()
        {
            try
            {
                await stillRunning;
                var outcome = await Complete(claimed, false, CancellationToken.None, error);
                RecordOutcome(claimed, outcome, Stopwatch.GetElapsedTime(started));
            }
            catch (Exception ex)
            {
                // For example the host has already been disposed: the lease expiring makes the message available.
                _logger.ConsumerBatchFailed(ex);
            }
            finally
            {
                _metrics.AbandonedRunning.Add(-1, consumer);
                _abandoned.TryRemove(run, out _);
                completion.SetResult();
            }
        }
    }

    /// <summary>
    ///     Gives a claimed message back because the processor is stopping, not because it failed: the attempt
    ///     isn't counted, and it is due again at once, for this or another instance.
    /// </summary>
    internal async Task<MessageOutcome> Release(ClaimedMessage claimed, CancellationToken cancellationToken)
    {
        var message = claimed.Message;
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<T>();
        var released = await dbContext.Set<ConsumerMessage>()
            .Where(m => m.Id == message.Id && m.AvailableAfter == message.AvailableAfter)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.AvailableAfter, claimed.DueAt)
                .SetProperty(m => m.Attempts, m => m.Attempts - 1), cancellationToken);
        if (released == 0)
        {
            return MessageOutcome.LeaseLost;
        }

        _logger.ConsumerMessageReleased(message.ConsumerType, message.Id);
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
            var retryAt = await WorkerClock.Now(dbContext, _timeProvider, _options.Value.UseDatabaseClock, cancellationToken) +
                          (long)_options.Value.GetRetryDelay(message.Attempts).TotalSeconds;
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

    private static Activity? StartActivity(ConsumerMessage message)
    {
        if (ParentContext(message) is not { } activityContext)
        {
            return AsyncMonolithInstrumentation.ActivitySource.StartActivity(
                AsyncMonolithInstrumentation.ProcessConsumerMessageActivity,
                kind: ActivityKind.Internal);
        }

        return AsyncMonolithInstrumentation.ActivitySource.StartActivity(
                AsyncMonolithInstrumentation.ProcessConsumerMessageActivity,
                parentContext: activityContext,
                kind: ActivityKind.Internal);
    }

    /// <summary>
    ///     The producer's trace context, or null if the message has none or it isn't valid (for example a row
    ///     written by hand), so a bad value never stops the message being processed.
    /// </summary>
    internal static ActivityContext? ParentContext(ConsumerMessage message)
    {
        if (message.TraceId is not { Length: 32 } traceId || message.SpanId is not { Length: 16 } spanId ||
            !traceId.All(char.IsAsciiHexDigitLower) || !spanId.All(char.IsAsciiHexDigitLower) ||
            traceId.All(c => c == '0') || spanId.All(c => c == '0'))
        {
            return null;
        }

        return new ActivityContext(ActivityTraceId.CreateFromString(traceId),
            ActivitySpanId.CreateFromString(spanId), ActivityTraceFlags.Recorded);
    }

    /// <summary>
    ///     Processes a single consumer message.
    /// </summary>
    /// <param name="message">The consumer message to process.</param>
    /// <param name="cancellationToken">The cancellation token to stop the execution.</param>
    /// <returns>
    ///     Success, the error, or <see cref="ConsumeResult.Stopped" /> if the consumer stopped because the processor
    ///     is stopping.
    /// </returns>
    internal async Task<ConsumeResult> Process(ConsumerMessage message, CancellationToken cancellationToken = default)
    {
        using var activity = StartActivity(message);

        activity?.AddTag("consumer_message.id", message.Id);
        activity?.AddTag("consumer_message.attempt", message.Attempts);
        activity?.AddTag("consumer_message.payload.type", message.PayloadType);
        activity?.AddTag("consumer_message.type", message.ConsumerType);

        var consumerTimeout = _consumerRegistry.ResolveConsumerTimeout(message);
        CancellationTokenSource? timeoutCancellationToken = null;
        IServiceScope? scope = null;
        try
        {
            var consumerType = _consumerRegistry.ResolveConsumerType(message);

            timeoutCancellationToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellationToken.CancelAfter(TimeSpan.FromSeconds(consumerTimeout));

            scope = _scopeFactory.CreateScope();

            var consumer = scope.ServiceProvider.GetRequiredService(consumerType);
            var context = ConsumeContext.For(message, _consumerRegistry.ResolveConsumerMaxAttempts(message));
            // Invoke off the dispatch loop so the deadline also covers work before the first await.
            var token = timeoutCancellationToken.Token;
            var consuming = Task.Run(() => ConsumerInvoker.Invoke(consumer, message, context,
                _options.Value.SerializerOptions, token), token);
            try
            {
                // Don't wait indefinitely for a consumer that ignores its cancellation token: it would hold up its
                // rail, and its lease would expire while it ran. Shutdown doesn't stop the wait: the consumer's
                // token is cancelled, and it is given the rest of its timeout to stop before its scope is disposed.
                await consuming.WaitAsync(TimeSpan.FromSeconds(consumerTimeout) + AbandonGracePeriod,
                    CancellationToken.None);
            }
            catch (TimeoutException ex) when (!consuming.IsFaulted)
            {
                // The consumer is still running: its scope (DbContext and other services) stays alive until it
                // finishes, and its eventual failure is observed so it isn't reported as unobserved.
                var ownedScope = scope;
                var ownedToken = timeoutCancellationToken;
                scope = null;
                timeoutCancellationToken = null;
                var finished = consuming.ContinueWith(t =>
                {
                    _ = t.Exception;
                    ownedScope.Dispose();
                    ownedToken.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                activity?.SetStatus(ActivityStatusCode.Error, Describe(ex));
                _logger.ConsumerAbandoned(message.ConsumerType, consumerTimeout);
                return ConsumeResult.Failure($"Timed out after {consumerTimeout} seconds and did not stop when cancelled.",
                    Abandoned: finished);
            }

            activity?.SetStatus(ActivityStatusCode.Ok);
            _logger.ConsumerMessageProcessed(message.ConsumerType);
            return ConsumeResult.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled because the processor is stopping (a deploy or scale-in), not because it failed.
            activity?.SetStatus(ActivityStatusCode.Unset);
            return ConsumeResult.Stopped;
        }
        catch (OperationCanceledException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, Describe(ex));
            _logger.ConsumerMessageFailed(ex, message.Attempts);
            return ConsumeResult.Failure($"Timed out after {consumerTimeout} seconds.");
        }
        catch (Exception ex)
        {
            // The same description goes to last_error and to the trace, so redacting it covers both.
            var description = Describe(ex);
            activity?.SetStatus(ActivityStatusCode.Error, description);
            activity?.AddTag("exception.type", ex.GetType().FullName);
            if (description is not null)
            {
                activity?.AddTag("exception.message", description);
            }

            _logger.ConsumerMessageFailed(ex, message.Attempts);
            return ConsumeResult.Failure(description);
        }
        finally
        {
            scope?.Dispose();
            timeoutCancellationToken?.Dispose();
        }
    }

    private const int MaxErrorLength = 2000;

    /// <summary>
    ///     Describes a consumer's exception for last_error and the trace, with
    ///     <see cref="AsyncMonolithOptions.DescribeError" /> when it is set.
    /// </summary>
    internal string? Describe(Exception exception)
    {
        string? description;
        if (_options.Value.DescribeError is { } describe)
        {
            try
            {
                description = describe(exception);
            }
            catch (Exception)
            {
                // Never let a redaction bug record the raw message: fall back to the type alone.
                description = exception.GetType().FullName;
            }
        }
        else
        {
            description = AsyncMonolithOptions.DefaultErrorDescription(exception);
        }

        return description is null || description.Length <= MaxErrorLength
            ? description
            : description[..MaxErrorLength];
    }
}

/// <summary>The result of running a consumer.</summary>
/// <param name="Failed">The attempt failed.</param>
/// <param name="Error">
///     A description of the failure. Can be null for a failure too, when <c>DescribeError</c> stores none.
/// </param>
/// <param name="WasStopped">The consumer stopped because the processor is stopping, so nothing failed.</param>
/// <param name="Abandoned">
///     For a consumer abandoned after its timeout: completes when it actually stops and its scope is disposed.
/// </param>
internal readonly record struct ConsumeResult(bool Failed, string? Error = null, bool WasStopped = false,
    Task? Abandoned = null)
{
    public static ConsumeResult Success => new(false);
    public static ConsumeResult Stopped => new(false, WasStopped: true);

    public static ConsumeResult Failure(string? error, Task? Abandoned = null) => new(true, error, false, Abandoned);
}

/// <summary>
///     A message claimed by a processor: the message (attempt counted, lease in AvailableAfter) and the time it
///     became due before it was leased.
/// </summary>
/// <remarks>
///     <paramref name="Exhausted" /> marks a message that had already used every attempt without an outcome being
///     recorded. It is poisoned without running the consumer again.
/// </remarks>
internal sealed record ClaimedMessage(ConsumerMessage Message, long DueAt, bool Exhausted = false);
