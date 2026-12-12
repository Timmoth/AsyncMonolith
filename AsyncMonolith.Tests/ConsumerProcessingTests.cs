using AsyncMonolith.Consumers;
using AsyncMonolith.Tests.Infra;
using AsyncMonolith.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     Behaviour of <see cref="ConsumerMessageProcessor{T}" /> for one batch, against in-memory SQLite.
/// </summary>
public class ConsumerProcessingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Successful_message_is_consumed_and_removed()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "a" });

        var processed = await host.ConsumerProcessor.ProcessBatch(Ct);

        processed.ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(1);
        (await host.ConsumerMessages()).ShouldBeEmpty();
        (await host.PoisonedMessages()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Empty_queue_processes_nothing()
    {
        await using var host = await SqliteTestHost.Create();

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Message_is_not_consumed_before_it_is_available()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "later" }, TimeSpan.FromSeconds(60));

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);
        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(0);

        host.Time.Advance(TimeSpan.FromSeconds(60));

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(1);
    }

    [Fact]
    public async Task Failed_message_is_retried_after_the_attempt_delay()
    {
        await using var host = await SqliteTestHost.Create(s => s.AttemptDelay = TimeSpan.FromSeconds(30));
        await host.Produce(new ExceptionConsumerMessage { Name = "boom" });
        var start = host.Now;

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);

        var message = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        message.Attempts.ShouldBe(1);
        message.AvailableAfter.ShouldBe(start + 30);

        // Not retried before the delay has passed
        host.Time.Advance(TimeSpan.FromSeconds(29));
        await host.ConsumerProcessor.ProcessBatch(Ct);
        host.Invocations.GetInvocationCount(nameof(ExceptionConsumer)).ShouldBe(1);

        host.Time.Advance(TimeSpan.FromSeconds(1));
        await host.ConsumerProcessor.ProcessBatch(Ct);
        host.Invocations.GetInvocationCount(nameof(ExceptionConsumer)).ShouldBe(2);
        (await host.ConsumerMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task Message_is_poisoned_after_the_configured_max_attempts()
    {
        await using var host = await SqliteTestHost.Create(s =>
        {
            s.MaxAttempts = 3;
            s.AttemptDelay = TimeSpan.FromSeconds(0);
        });
        await host.Produce(new ExceptionConsumerMessage { Name = "boom" }, deduplicationKey: "insert-1");
        var original = (await host.ConsumerMessages()).ShouldHaveSingleItem();

        for (var i = 0; i < 3; i++)
        {
            await host.ConsumerProcessor.ProcessBatch(Ct);
        }

        host.Invocations.GetInvocationCount(nameof(ExceptionConsumer)).ShouldBe(3);
        (await host.ConsumerMessages()).ShouldBeEmpty();

        var poisoned = (await host.PoisonedMessages()).ShouldHaveSingleItem();
        poisoned.Id.ShouldBe(original.Id);
        poisoned.Attempts.ShouldBe(3);
        poisoned.ConsumerType.ShouldBe(nameof(ExceptionConsumer));
        poisoned.PayloadType.ShouldBe(nameof(ExceptionConsumerMessage));
        poisoned.Payload.ShouldBe(original.Payload);
        poisoned.DeduplicationKey.ShouldBe("insert-1");
        poisoned.CreatedAt.ShouldBe(original.CreatedAt);
        poisoned.AvailableAfter.ShouldBe(original.AvailableAfter, "it records when the message last became due");
        poisoned.RailId.ShouldBe(original.RailId);

        // Poisoned messages are never picked up again
        await host.ConsumerProcessor.ProcessBatch(Ct);
        host.Invocations.GetInvocationCount(nameof(ExceptionConsumer)).ShouldBe(3);
    }

    [Fact]
    public async Task Consumer_attempts_attribute_overrides_the_default_max_attempts()
    {
        await using var host = await SqliteTestHost.Create(s =>
        {
            s.MaxAttempts = 10;
            s.AttemptDelay = TimeSpan.FromSeconds(0);
        });
        await host.Produce(new ExceptionConsumer2AttemptsMessage { Name = "boom" });

        await host.ConsumerProcessor.ProcessBatch(Ct);
        (await host.PoisonedMessages()).ShouldBeEmpty();

        await host.ConsumerProcessor.ProcessBatch(Ct);
        (await host.PoisonedMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task Max_attempts_of_one_poisons_on_the_first_failure()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAttempts = 1);
        await host.Produce(new ExceptionConsumerMessage { Name = "boom" });

        await host.ConsumerProcessor.ProcessBatch(Ct);

        (await host.ConsumerMessages()).ShouldBeEmpty();
        (await host.PoisonedMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task Consumer_that_exceeds_its_timeout_counts_as_a_failed_attempt()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new TimeoutConsumerMessage { Delay = 5 });

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);

        host.Invocations.GetInvocationCount(nameof(TimeoutConsumer)).ShouldBe(1);
        (await host.ConsumerMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task A_consumer_that_ignores_cancellation_is_abandoned_after_its_timeout()
    {
        await using var host = await SqliteTestHost.Create(fileDatabase: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Ignores its token until released.
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = _ => release.Task;
        await host.Produce(new StubbornMessage());
        await host.Produce(new SingleConsumerMessage { Name = "after" });
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);

        // 1 second timeout + 2 second grace, and the rest of the batch isn't held up.
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(1);

        // While it is still running, the message stays leased, so no retry can start alongside it.
        var leased = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        leased.Attempts.ShouldBe(1);
        leased.AvailableAfter.ShouldBeGreaterThan(host.Now);
        leased.LastError.ShouldBeNull();

        release.SetResult();
        await host.ConsumerProcessor.WaitForAbandoned().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // Its scope was still alive when it carried on, and only now is the failure recorded.
        host.Invocations.GetInvocationCount($"{nameof(StubbornConsumer)}:scope still usable").ShouldBe(1);
        var stubborn = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        stubborn.Attempts.ShouldBe(1);
        stubborn.LastError.ShouldBe("Timed out after 1 seconds and did not stop when cancelled.");
        stubborn.AvailableAfter.ShouldBe(host.Now + 10);
    }

    [Fact]
    public async Task Batch_size_limits_how_many_messages_are_processed_at_once()
    {
        await using var host = await SqliteTestHost.Create(s => s.BatchSize = 2);
        for (var i = 0; i < 5; i++)
        {
            await host.Produce(new SingleConsumerMessage { Name = $"m{i}" });
        }

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(2);
        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(2);
        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);
        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);
        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(5);
    }

    [Fact]
    public async Task Earliest_due_messages_are_processed_first()
    {
        await using var host = await SqliteTestHost.Create(s => s.BatchSize = 1);
        await host.Produce(new OrderedMessage { Name = "newer" });
        await host.Produce(new OrderedMessage { Name = "older" });

        // Make the second message due first, so order can't come from insertion, creation or id order.
        await host.Change(db =>
        {
            var messages = db.ConsumerMessages.ToList();
            messages.Single(m => m.Payload.Contains("older", StringComparison.Ordinal)).AvailableAfter = host.Now - 10;
        });

        await host.ConsumerProcessor.ProcessBatch(Ct);
        await host.ConsumerProcessor.ProcessBatch(Ct);

        host.Invocations.Order.ShouldBe(["OrderedConsumer:older", "OrderedConsumer:newer"]);
    }

    [Fact]
    public async Task Messages_created_in_the_same_second_are_taken_in_id_order()
    {
        await using var host = await SqliteTestHost.Create(s => s.BatchSize = 1);
        await host.Produce(new OrderedMessage { Name = "first" });
        await host.Produce(new OrderedMessage { Name = "second" });
        // Swap the ids so that id order differs from insertion order.
        var ids = (await host.ConsumerMessages()).Select(m => m.Id).ToList();
        await host.Change(db =>
        {
            db.ConsumerMessages.RemoveRange(db.ConsumerMessages);
        });
        await host.Change(db =>
        {
            db.ConsumerMessages.Add(Message(ids[1], "first", host.Now));
            db.ConsumerMessages.Add(Message(ids[0], "second", host.Now));
        });

        await host.ConsumerProcessor.ProcessBatch(Ct);
        await host.ConsumerProcessor.ProcessBatch(Ct);

        host.Invocations.Order.ShouldBe(["OrderedConsumer:second", "OrderedConsumer:first"]);
    }

    private static ConsumerMessage Message(string id, string name, long now) => new()
    {
        Id = id,
        CreatedAt = now,
        AvailableAfter = now,
        Attempts = 0,
        ConsumerType = nameof(OrderedConsumer),
        RailId = 0,
        PayloadType = nameof(OrderedMessage),
        Payload = System.Text.Json.JsonSerializer.Serialize(new OrderedMessage { Name = name }),
        DeduplicationKey = id,
        TraceId = null,
        SpanId = null
    };

    [Fact]
    public async Task Each_consumer_of_a_payload_succeeds_or_fails_independently()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new MixedOutcomeMessage());

        var processed = await host.ConsumerProcessor.ProcessBatch(Ct);

        processed.ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(MixedSuccessConsumer)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(MixedFailureConsumer)).ShouldBe(1);
        var remaining = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        remaining.ConsumerType.ShouldBe(nameof(MixedFailureConsumer));
        remaining.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task Processor_only_takes_messages_for_its_own_rail()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new RailConsumerMessage());

        // The default processor runs rail 0
        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(RailConsumer0)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(RailConsumer1)).ShouldBe(0);
        host.Invocations.GetInvocationCount(nameof(RailConsumer2)).ShouldBe(0);

        var rail1 = ActivatorUtilities.CreateInstance<ConsumerMessageProcessor<TestDbContext>>(host.Services);
        rail1.SetRailId(1);
        (await rail1.ProcessBatch(Ct)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(RailConsumer1)).ShouldBe(1);

        (await host.ConsumerMessages()).ShouldHaveSingleItem().ConsumerType.ShouldBe(nameof(RailConsumer2));
    }

    [Fact]
    public async Task Unknown_consumer_type_counts_as_a_failed_attempt()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "a" });
        await host.Change(db => db.ConsumerMessages.Single().ConsumerType = "RemovedConsumer");

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);

        (await host.ConsumerMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task Payload_that_deserializes_to_null_counts_as_a_failed_attempt()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "a" });
        await host.Change(db => db.ConsumerMessages.Single().Payload = "null");

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);

        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(0);
        (await host.ConsumerMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task Parallel_consumers_in_a_batch_run_concurrently()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new ParallelProbeMessage());
        await host.Produce(new ParallelProbeMessage());

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(2);

        host.Services.GetRequiredService<ConcurrencyProbe>().Max.ShouldBe(2);
    }

    [Fact]
    public async Task Sequential_consumers_in_a_batch_run_one_at_a_time()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SequentialProbeMessage());
        await host.Produce(new SequentialProbeMessage());

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(2);

        host.Services.GetRequiredService<ConcurrencyProbe>().Max.ShouldBe(1);
    }

    [Fact]
    public async Task Sequential_messages_are_leased_long_enough_to_wait_behind_the_ones_before_them()
    {
        await using var host = await SqliteTestHost.Create(s => s.DefaultConsumerTimeout = TimeSpan.FromSeconds(10));
        foreach (var name in new[] { "a", "b", "c" })
        {
            await host.Produce(new SequentialHookMessage { Name = name });
            host.Time.Advance(TimeSpan.FromSeconds(1));
        }

        var claimed = await host.ConsumerProcessor.ClaimBatch(Ct);

        // Each waits for the one before it to time out (10 s) and be abandoned (2 s), then has its own lease.
        claimed.Select(c => c.Message.AvailableAfter - host.Now).ShouldBe([40, 52, 64]);
    }

    [Fact]
    public async Task A_sequential_message_lease_is_renewed_when_it_starts()
    {
        await using var host = await SqliteTestHost.Create(s => s.DefaultConsumerTimeout = TimeSpan.FromSeconds(10),
            fileDatabase: true);
        await host.Produce(new SequentialHookMessage { Name = "slow" });
        host.Time.Advance(TimeSpan.FromSeconds(1));
        await host.Produce(new SequentialHookMessage { Name = "next" });
        long? leaseWhileRunning = null;
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = async name =>
        {
            if (name == "slow")
            {
                // Longer than the next message's original lease (52 s).
                host.Time.Advance(TimeSpan.FromSeconds(60));
            }
            else
            {
                leaseWhileRunning = (await host.ConsumerMessages()).ShouldHaveSingleItem().AvailableAfter;
            }
        };

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(2);

        leaseWhileRunning.ShouldBe(host.Now + 40);
        (await host.ConsumerMessages()).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_sequential_message_claimed_elsewhere_while_it_waited_is_not_run_again()
    {
        await using var host = await SqliteTestHost.Create(fileDatabase: true);
        await host.Produce(new SequentialHookMessage { Name = "slow" });
        host.Time.Advance(TimeSpan.FromSeconds(1));
        await host.Produce(new SequentialHookMessage { Name = "next" });
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = async name =>
        {
            if (name == "slow")
            {
                // Another instance claims the next message (its lease ran out while this one was slow).
                await host.Change(db =>
                {
                    var next = db.ConsumerMessages.Single(m => m.Payload.Contains("next"));
                    next.Attempts++;
                    next.AvailableAfter += 1000;
                });
            }
        };

        var logs = new CapturingLoggerProvider();
        host.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);

        host.Invocations.GetInvocationCount($"{nameof(SequentialHookConsumer)}:slow").ShouldBe(1);
        host.Invocations.GetInvocationCount($"{nameof(SequentialHookConsumer)}:next").ShouldBe(0);
        logs.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.StartsWith("Lost the lease on message",
            StringComparison.Ordinal));
        (await host.ConsumerMessages()).ShouldHaveSingleItem().Payload.ShouldContain("next");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopping_waits_for_running_consumers_and_records_what_they_finish(bool sequential)
    {
        await using var host = await SqliteTestHost.Create(fileDatabase: true);
        if (sequential)
        {
            await host.Produce(new SequentialHookMessage { Name = "running" });
        }
        else
        {
            await host.Produce(new ParallelHookMessage { Name = "running" });
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = async _ =>
        {
            started.SetResult();
            // Finishes its work shortly after shutdown begins, without checking its token.
            await finish.Task;
        };
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var batch = host.ConsumerProcessor.ProcessBatch(stopping.Token);
        await started.Task.WaitAsync(Ct);
        await stopping.CancelAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);

        batch.IsCompleted.ShouldBeFalse("the batch must wait for its running consumer");
        finish.SetResult();
        (await batch.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe(1);
        (await host.ConsumerMessages()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Stopping_releases_in_flight_messages_without_counting_the_attempt()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAttempts = 1, fileDatabase: true);
        await host.Produce(new ParallelHookMessage { Name = "in flight" });
        var dueAt = (await host.ConsumerMessages()).Single().AvailableAfter;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = async _ =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, stopping.Token);
        };

        var batch = host.ConsumerProcessor.ProcessBatch(stopping.Token);
        await started.Task.WaitAsync(Ct);
        await stopping.CancelAsync();

        (await batch.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe(0);
        (await host.PoisonedMessages()).ShouldBeEmpty();
        var released = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        released.Attempts.ShouldBe(0);
        released.AvailableAfter.ShouldBe(dueAt);
        released.LastError.ShouldBeNull();
    }

    [Fact]
    public async Task Stopping_releases_the_rest_of_a_sequential_group_without_running_it()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAttempts = 1, fileDatabase: true);
        await host.Produce(new SequentialHookMessage { Name = "first" });
        host.Time.Advance(TimeSpan.FromSeconds(1));
        await host.Produce(new SequentialHookMessage { Name = "second" });
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = async _ =>
        {
            // The app starts stopping while the first message runs; this consumer finishes its work anyway.
            await stopping.CancelAsync();
        };

        (await host.ConsumerProcessor.ProcessBatch(stopping.Token)).ShouldBe(1);

        host.Invocations.GetInvocationCount($"{nameof(SequentialHookConsumer)}:second").ShouldBe(0);
        (await host.PoisonedMessages()).ShouldBeEmpty();
        var released = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        released.Payload.ShouldContain("second");
        released.Attempts.ShouldBe(0);
    }

    [Fact]
    public async Task Consumer_that_writes_to_the_database_succeeds_on_sqlite()
    {
        // Each DbContext has its own connection, as in a real host. The batch must not hold the
        // database's write lock while consumers run.
        await using var host = await SqliteTestHost.Create(fileDatabase: true);
        await host.Produce(new WritingConsumerMessage { Name = "follow-up" });

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);

        (await host.PoisonedMessages()).ShouldBeEmpty();
        (await host.ConsumerMessages()).ShouldHaveSingleItem().ConsumerType.ShouldBe(nameof(SingleConsumer));
    }

    [Fact]
    public async Task Claimed_message_is_leased_so_other_processors_skip_it()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new TimeoutConsumerMessage { Delay = 0 });

        // Simulate a processor that claimed the message and then crashed before finishing it.
        var claimed = await host.ConsumerProcessor.ClaimBatch(Ct);
        claimed.ShouldHaveSingleItem().Message.Attempts.ShouldBe(1);

        // While the lease (consumer timeout + grace period) is held, nobody else picks it up.
        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);
        host.Invocations.GetInvocationCount(nameof(TimeoutConsumer)).ShouldBe(0);

        // Once the lease expires, the message is processed again and the crashed attempt counts.
        host.Time.Advance(TimeSpan.FromSeconds(1 + ConsumerMessageStore<TestDbContext>.LeaseGracePeriodSeconds));
        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(TimeoutConsumer)).ShouldBe(1);
    }

    [Fact]
    public async Task A_stale_failure_cannot_reschedule_a_message_claimed_by_another_worker()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "a" });
        var first = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();
        host.Time.Advance(TimeSpan.FromSeconds(first.Message.AvailableAfter - host.Now + 1));
        var second = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();

        var outcome = await host.ConsumerProcessor.Store.Complete(first, success: false, Ct, "stale failure");

        outcome.ShouldBe(MessageOutcome.LeaseLost);
        var pending = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        pending.AvailableAfter.ShouldBe(second.Message.AvailableAfter);
        pending.LastError.ShouldBeNull();
        (await host.ConsumerProcessor.Store.Complete(second, success: true, Ct)).ShouldBe(MessageOutcome.Consumed);
        (await host.ConsumerMessages()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Completing_a_message_whose_lease_was_taken_over_leaves_it_alone()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "a" });
        var claimed = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();

        // Another processor re-claimed the message after our lease expired.
        await host.Change(db => db.ConsumerMessages.Single().AvailableAfter = claimed.Message.AvailableAfter + 100);

        await host.ConsumerProcessor.Store.Complete(claimed, success: true, Ct);

        (await host.ConsumerMessages()).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_stale_claim_cannot_renew_its_lease()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "a" });
        var claimed = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();

        // Let the lease run out and another processor claim it.
        host.Time.Advance(TimeSpan.FromSeconds(41));
        var takenOver = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();

        (await host.ConsumerProcessor.Store.RenewLease(claimed, Ct)).ShouldBeFalse();
        (await host.ConsumerProcessor.Store.Release(claimed, Ct)).ShouldBe(MessageOutcome.LeaseLost);

        // The message is still held by the takeover: the old owner's release restored nothing.
        var pending = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        pending.AvailableAfter.ShouldBe(takenOver.Message.AvailableAfter);
        pending.Attempts.ShouldBe(takenOver.Message.Attempts);
    }

    [Fact]
    public async Task A_poisoned_insert_failure_rolls_back_and_restores_the_pending_message()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAttempts = 1);
        await host.Produce(new ExceptionConsumerMessage { Name = "boom" }, deduplicationKey: "insert-1");
        var message = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        var claimed = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();
        claimed.Message.Attempts.ShouldBe(1);

        // A poisoned row with the same id already exists: the poison insert must fail and roll back.
        await host.Change(db => db.PoisonedMessages.Add(new PoisonedMessage
        {
            Id = message.Id,
            Attempts = message.Attempts,
            AvailableAfter = message.AvailableAfter,
            ConsumerType = message.ConsumerType,
            CreatedAt = message.CreatedAt,
            Payload = message.Payload,
            PayloadType = message.PayloadType,
            DeduplicationKey = message.DeduplicationKey,
            RailId = message.RailId,
            TraceId = null,
            SpanId = null
        }));

        await Should.ThrowAsync<DbUpdateException>(() =>
            host.ConsumerProcessor.Store.Complete(claimed, success: false, Ct));

        // The pending row is restored by the rollback: not deleted, and no new poisoned row added.
        var pending = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        pending.Id.ShouldBe(message.Id);
        pending.Attempts.ShouldBe(1);
        pending.AvailableAfter.ShouldBe(claimed.Message.AvailableAfter);
        pending.LastError.ShouldBeNull();
        var poisoned = await host.PoisonedMessages();
        poisoned.Count.ShouldBe(1);
        poisoned.Single().Id.ShouldBe(message.Id);
    }
}
