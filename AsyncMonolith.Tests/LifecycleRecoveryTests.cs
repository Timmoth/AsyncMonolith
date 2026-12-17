using AsyncMonolith.Consumers;
using AsyncMonolith.Producers;
using AsyncMonolith.Utilities;
using AsyncMonolith.Tests.Infra;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AsyncMonolith.Tests;

public class LifecycleRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Business_write_and_fanout_share_commit_or_rollback(bool commit)
    {
        await using var host = await SqliteTestHost.Create(fileDatabase: true);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE orders (id INTEGER PRIMARY KEY)", Ct);
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO orders VALUES (1)", Ct);
            await scope.ServiceProvider.GetRequiredService<IProducerService>()
                .Produce(new MultiConsumerMessage { Name = "order" }, cancellationToken: Ct);
            await db.SaveChangesAsync(Ct);
            if (commit)
                await tx.CommitAsync(Ct);
            else
                await tx.RollbackAsync(Ct);
        }

        (await host.Query(db => db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM orders").SingleAsync(Ct)))
            .ShouldBe(commit ? 1 : 0);
        var messages = await host.ConsumerMessages();
        messages.Count.ShouldBe(commit ? 2 : 0);
        messages.Select(m => m.ConsumerType).Distinct().Count().ShouldBe(messages.Count);
    }

    private static async Task ApplyEffect(SqliteTestHost host, string messageId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO receipts VALUES ({messageId}) ON CONFLICT DO NOTHING", Ct);
        if (inserted == 1)
            await db.Database.ExecuteSqlRawAsync("UPDATE balance SET value = value + 1", Ct);
        await tx.CommitAsync(Ct);
    }

    [Fact]
    public async Task Simulated_restart_after_side_effect_preserves_receipt_and_rejects_stale_writes()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "queue.db");
        try
        {
            ClaimedMessage first;
            await using (var host = await SqliteTestHost.Create(existingDatabasePath: path))
            {
                await host.Query(db => db.Database.ExecuteSqlRawAsync(
                    "CREATE TABLE receipts (id TEXT PRIMARY KEY); CREATE TABLE balance (value INTEGER); INSERT INTO balance VALUES (0)", Ct));
                await host.Produce(new SingleConsumerMessage { Name = "credit" });
                first = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();
                await ApplyEffect(host, first.Message.Id);
                // Drop the entire service provider without releasing or acknowledging the claim.
            }

            await using var restarted = await SqliteTestHost.Create(existingDatabasePath: path);
            var worker = restarted.ConsumerProcessor;
            var deadline = DateTimeOffset.FromUnixTimeSeconds(first.Message.AvailableAfter);
            restarted.Time.SetUtcNow(deadline.AddSeconds(-1));
            (await worker.ClaimBatch(Ct)).ShouldBeEmpty();
            restarted.Time.Advance(TimeSpan.FromSeconds(1));
            var second = (await worker.ClaimBatch(Ct)).ShouldHaveSingleItem();
            second.Message.Id.ShouldBe(first.Message.Id);
            second.Message.Attempts.ShouldBe(2);
            (await worker.Store.RenewLease(first, Ct)).ShouldBeFalse();
            (await worker.Store.Release(first, Ct)).ShouldBe(MessageOutcome.LeaseLost);
            (await worker.Store.Complete(first, true, Ct)).ShouldBe(MessageOutcome.LeaseLost);
            (await worker.Store.Complete(first, false, Ct, "stale")).ShouldBe(MessageOutcome.LeaseLost);
            var held = (await restarted.ConsumerMessages()).ShouldHaveSingleItem();
            held.AvailableAfter.ShouldBe(second.Message.AvailableAfter);
            held.Attempts.ShouldBe(second.Message.Attempts);
            held.Payload.ShouldBe(first.Message.Payload);
            await ApplyEffect(restarted, second.Message.Id);
            (await worker.Store.Complete(second, true, Ct)).ShouldBe(MessageOutcome.Consumed);
            (await restarted.ConsumerMessages()).ShouldBeEmpty();
            (await restarted.Query(db => db.Database.SqlQueryRaw<int>("SELECT value AS Value FROM balance").SingleAsync(Ct)))
                .ShouldBe(1);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Poison_insert_failure_rolls_back_the_pending_delete()
    {
        await using var host = await SqliteTestHost.Create(o => o.MaxAttempts = 1, fileDatabase: true);
        await host.Produce(new StubbornMessage());
        var worker = host.ConsumerProcessor;
        var claim = (await worker.ClaimBatch(Ct)).ShouldHaveSingleItem();
        await host.Query(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER refuse_poison BEFORE INSERT ON poisoned_messages BEGIN SELECT RAISE(ABORT, 'test failure'); END", Ct));
        await Should.ThrowAsync<DbUpdateException>(() => worker.Store.Complete(claim, false, Ct));
        var pending = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        pending.Id.ShouldBe(claim.Message.Id);
        pending.Attempts.ShouldBe(1);
        pending.AvailableAfter.ShouldBe(claim.Message.AvailableAfter);
        pending.LastError.ShouldBeNull();
        (await host.PoisonedMessages()).ShouldBeEmpty();
        await host.Query(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse_poison", Ct));
        host.Time.SetUtcNow(DateTimeOffset.FromUnixTimeSeconds(claim.Message.AvailableAfter));
        (await worker.ProcessBatch(Ct)).ShouldBe(0);
        host.Invocations.GetInvocationCount(nameof(StubbornConsumer)).ShouldBe(0);
        (await host.PoisonedMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(1);
        (await host.ConsumerMessages()).ShouldBeEmpty();
    }
}
