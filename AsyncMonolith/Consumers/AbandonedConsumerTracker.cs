using System.Collections.Concurrent;
using AsyncMonolith.Utilities;
using Microsoft.Extensions.Logging;

namespace AsyncMonolith.Consumers;

internal sealed class AbandonedConsumerTracker(ILogger logger, AsyncMonolithMetrics metrics)
{
    private readonly ConcurrentDictionary<long, Task> _abandoned = new();
    private long _abandonedRuns;
    private bool _paused;

    internal Task WaitForCompletion() => Task.WhenAll(_abandoned.Values);

    internal bool AtLimit(int railId, int limit)
    {
        var running = _abandoned.Count;
        if (running >= limit)
        {
            if (!_paused)
            {
                _paused = true;
                logger.RailPausedForAbandonedConsumers(railId, running);
            }

            return true;
        }

        if (_paused)
        {
            _paused = false;
            logger.RailResumed(railId);
        }

        return false;
    }

    internal void Track(string consumerName, Task stillRunning, Func<Task> recordOutcome)
    {
        var consumer = new KeyValuePair<string, object?>("consumer_type", consumerName);
        metrics.AbandonedRunning.Add(1, consumer);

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
                await recordOutcome();
            }
            catch (Exception ex)
            {
                // For example the host has already been disposed: the lease expiring makes the message available.
                logger.ConsumerBatchFailed(ex);
            }
            finally
            {
                metrics.AbandonedRunning.Add(-1, consumer);
                _abandoned.TryRemove(run, out _);
                completion.SetResult();
            }
        }
    }
}
