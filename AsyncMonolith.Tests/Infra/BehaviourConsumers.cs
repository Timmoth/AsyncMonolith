using System.Text.Json.Serialization;
using AsyncMonolith.Consumers;

namespace AsyncMonolith.Tests.Infra;

/// <summary>Records the payload name, so tests can check which messages ran and in what order.</summary>
public class OrderedMessage : IConsumerPayload
{
    [JsonPropertyName("name")] public required string Name { get; set; }
}

public class OrderedConsumer(TestConsumerInvocations invocations) : IConsumer<OrderedMessage>
{
    public Task Consume(OrderedMessage payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        invocations.Increment($"{nameof(OrderedConsumer)}:{payload.Name}");
        return Task.CompletedTask;
    }
}

/// <summary>One payload, two consumers: one always succeeds, one always fails.</summary>
public class MixedOutcomeMessage : IConsumerPayload
{
}

public class MixedSuccessConsumer(TestConsumerInvocations invocations) : IConsumer<MixedOutcomeMessage>
{
    public Task Consume(MixedOutcomeMessage payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        invocations.Increment(nameof(MixedSuccessConsumer));
        return Task.CompletedTask;
    }
}

public class MixedFailureConsumer(TestConsumerInvocations invocations) : IConsumer<MixedOutcomeMessage>
{
    public Task Consume(MixedOutcomeMessage payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        invocations.Increment(nameof(MixedFailureConsumer));
        throw new InvalidOperationException("Always fails");
    }
}

/// <summary>Non-positive attribute values fall back to the configured defaults.</summary>
// The consumers below have invalid attribute values, so registering them fails at startup. They are generic type
// definitions, which assembly scanning skips, so they don't break every registry built from this assembly. Tests
// close them (for example InvalidTimeoutConsumer<int>) and register them explicitly.
[ConsumerTimeout(0)]
public class ZeroTimeoutConsumer<TMarker> : IConsumer<SingleConsumerMessage>
{
    public Task Consume(SingleConsumerMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

[ConsumerTimeout(3601)]
public class LongTimeoutConsumer<TMarker> : IConsumer<SingleConsumerMessage>
{
    public Task Consume(SingleConsumerMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

[ConsumerAttempts(0)]
public class ZeroAttemptsConsumer<TMarker> : IConsumer<SingleConsumerMessage>
{
    public Task Consume(SingleConsumerMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

[ConsumerRailId(-1)]
public class NegativeRailConsumer<TMarker> : IConsumer<SingleConsumerMessage>
{
    public Task Consume(SingleConsumerMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

[ConsumerTimeout(3600)]
[ConsumerAttempts(1)]
public class BoundaryAttributesConsumer<TMarker> : IConsumer<SingleConsumerMessage>
{
    public Task Consume(SingleConsumerMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

/// <summary>Tracks how many consumers are running at once.</summary>
public sealed class ConcurrencyProbe
{
    private int _current;
    private int _max;
    private readonly TaskCompletionSource _bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Max => Volatile.Read(ref _max);

    public async Task Enter(int expectedConcurrency, CancellationToken cancellationToken)
    {
        var current = Interlocked.Increment(ref _current);
        int max;
        do
        {
            max = Volatile.Read(ref _max);
        } while (current > max && Interlocked.CompareExchange(ref _max, current, max) != max);

        if (current >= expectedConcurrency)
        {
            _bothStarted.TrySetResult();
        }

        // Wait briefly for the other consumer; sequential execution never gets here twice at once.
        await Task.WhenAny(_bothStarted.Task, Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken));
        Interlocked.Decrement(ref _current);
    }
}

public class ParallelProbeMessage : IConsumerPayload
{
}

[ConsumerExecutionMode(ConsumerExecutionMode.Parallel)]
public class ParallelProbeConsumer(ConcurrencyProbe probe) : IConsumer<ParallelProbeMessage>
{
    public Task Consume(ParallelProbeMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        probe.Enter(2, cancellationToken);
}

public class SequentialProbeMessage : IConsumerPayload
{
}

[ConsumerExecutionMode(ConsumerExecutionMode.Sequential)]
public class SequentialProbeConsumer(ConcurrencyProbe probe) : IConsumer<SequentialProbeMessage>
{
    public Task Consume(SequentialProbeMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        probe.Enter(2, cancellationToken);
}

/// <summary>A callback the hook consumers run, so a test can act while a batch is mid-way.</summary>
public sealed class ConsumerHook
{
    public Func<string, Task>? OnConsume { get; set; }
}

public class SequentialHookMessage : IConsumerPayload
{
    [JsonPropertyName("name")] public required string Name { get; set; }
}

[ConsumerExecutionMode(ConsumerExecutionMode.Sequential)]
public class SequentialHookConsumer(ConsumerHook hook, TestConsumerInvocations invocations)
    : IConsumer<SequentialHookMessage>
{
    public async Task Consume(SequentialHookMessage payload, ConsumeContext context,
        CancellationToken cancellationToken)
    {
        invocations.Increment($"{nameof(SequentialHookConsumer)}:{payload.Name}");
        if (hook.OnConsume is { } onConsume)
        {
            await onConsume(payload.Name);
        }
    }
}

public class ParallelHookMessage : IConsumerPayload
{
    [JsonPropertyName("name")] public required string Name { get; set; }
}

[ConsumerExecutionMode(ConsumerExecutionMode.Parallel)]
public class ParallelHookConsumer(ConsumerHook hook, TestConsumerInvocations invocations)
    : IConsumer<ParallelHookMessage>
{
    public async Task Consume(ParallelHookMessage payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        invocations.Increment($"{nameof(ParallelHookConsumer)}:{payload.Name}");
        if (hook.OnConsume is { } onConsume)
        {
            await onConsume(payload.Name);
        }
    }
}
