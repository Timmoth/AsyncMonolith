using AsyncMonolith.Consumers;
using AsyncMonolith.Tests.Infra;
using AsyncMonolith.Utilities;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     Precise lifecycle assertions not covered by <see cref="LifecycleRecoveryTests" />: graceful release
///     restores the original due time and attempt count, and recovery of an exhausted claim poisons the
///     message without invoking the handler again.
/// </summary>
public class LifecycleCrashRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_graceful_release_restores_the_attempt_and_due_time()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "m" });
        var claimed = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();

        var outcome = await host.ConsumerProcessor.Store.Release(claimed, Ct);
        outcome.ShouldBe(MessageOutcome.Released);

        // The attempt is not counted and the message is due again at once.
        var row = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        row.Attempts.ShouldBe(0);
        row.AvailableAfter.ShouldBe(claimed.DueAt);

        // The message can be claimed again.
        (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_final_allowed_attempt_without_an_outcome_is_poisoned_without_running_again()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAttempts = 1);
        await host.Produce(new ExceptionConsumerMessage { Name = "boom" });

        // The attempt is claimed, then the worker dies before recording an outcome.
        var claimed = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();
        host.Time.Advance(TimeSpan.FromSeconds(claimed.Message.AvailableAfter - host.Now));

        // Recovery poisons it once, without invoking the handler again.
        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);
        host.Invocations.GetInvocationCount(nameof(ExceptionConsumer)).ShouldBe(0);
        var poisoned = (await host.PoisonedMessages()).ShouldHaveSingleItem();
        poisoned.Attempts.ShouldBe(1);
        (await host.ConsumerMessages()).ShouldBeEmpty();
    }
}
