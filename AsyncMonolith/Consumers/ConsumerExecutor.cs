using System.Diagnostics;
using AsyncMonolith.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AsyncMonolith.Consumers;

internal sealed class ConsumerExecutor(ConsumerRegistry registry, IServiceScopeFactory scopeFactory,
    IOptions<AsyncMonolithOptions> options, ILogger logger)
{
    internal static readonly TimeSpan AbandonGracePeriod = TimeSpan.FromSeconds(2);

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

        var consumerTimeout = registry.ResolveConsumerTimeout(message);
        CancellationTokenSource? timeoutCancellationToken = null;
        IServiceScope? scope = null;
        try
        {
            var consumerType = registry.ResolveConsumerType(message);

            timeoutCancellationToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCancellationToken.CancelAfter(TimeSpan.FromSeconds(consumerTimeout));

            scope = scopeFactory.CreateScope();

            var consumer = scope.ServiceProvider.GetRequiredService(consumerType);
            var context = ConsumeContext.For(message, registry.ResolveConsumerMaxAttempts(message));
            // Invoke off the dispatch loop so the deadline also covers work before the first await.
            var token = timeoutCancellationToken.Token;
            var consuming = Task.Run(() => ConsumerInvoker.Invoke(consumer, message, context,
                options.Value.SerializerOptions, token), token);
            try
            {
                // Don't wait indefinitely for a consumer that ignores its cancellation token: it would hold up its
                // rail, and its lease would expire while it ran. Shutdown doesn't stop the wait: the consumer's
                // token is cancelled, and it is given the rest of its timeout to stop before its scope is disposed.
                await ObserveCompletion(consuming).WaitAsync(TimeSpan.FromSeconds(consumerTimeout) + AbandonGracePeriod,
                    CancellationToken.None);
            }
            catch (TimeoutException ex)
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
                logger.ConsumerAbandoned(message.ConsumerType, consumerTimeout);
                return ConsumeResult.Failure($"Timed out after {consumerTimeout} seconds and did not stop when cancelled.",
                    Abandoned: finished);
            }

            await consuming;
            activity?.SetStatus(ActivityStatusCode.Ok);
            logger.ConsumerMessageProcessed(message.ConsumerType);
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
            logger.ConsumerMessageFailed(ex, message.Attempts);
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

            logger.ConsumerMessageFailed(ex, message.Attempts);
            return ConsumeResult.Failure(description);
        }
        finally
        {
            scope?.Dispose();
            timeoutCancellationToken?.Dispose();
        }
    }

    // WaitAsync must distinguish its own deadline from an exception raised by the consumer.
    // Await the original task separately to preserve its actual outcome.
    private static async Task ObserveCompletion(Task task) =>
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private const int MaxErrorLength = 2000;

    /// <summary>
    ///     Describes a consumer's exception for last_error and the trace, with
    ///     <see cref="AsyncMonolithOptions.DescribeError" /> when it is set.
    /// </summary>
    internal string? Describe(Exception exception)
    {
        string? description;
        if (options.Value.DescribeError is { } describe)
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
