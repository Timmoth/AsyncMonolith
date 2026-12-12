- **Independent Consumption**: Each message will be consumed independently by each consumer set up to handle it.
- **Periodic Querying**: Each instance of your app will periodically query the `consumer_messages` table for a batch of available messages to process.
  - After a batch that wasn't full it waits `IdlePollInterval` before looking again; after a full batch it waits `BusyPollInterval`.
- **Multiple instances**: Any number of app instances can process the same tables, with any database. A processor claims each message with a conditional update, so a message is only ever claimed by one processor at a time, and each schedule occurrence fires once. On PostgreSQL, SQL Server, MySQL, MariaDB and Oracle, processors also lock rows while claiming, so processors skip each other's batches instead of competing for them.
- **Rails**: Each rail (`[ConsumerRailId]`) gets its own processor, so a slow consumer on one rail doesn't hold up consumers on another. A message's rail is stored when it is produced. If you move a consumer to another rail, its pending messages are moved to the new rail when the app starts (and hourly after that), so changing `[ConsumerRailId]` is safe. Messages for a consumer that no longer exists, on a rail with no processor, are logged as a warning, because nothing will ever process them.
- **Batching**: Consumer messages will be read from the `consumer_messages` table in batches defined by `BatchSize`.
- **Idempotency**: Ensure your Consumers are idempotent, since they will be retried on failure.
- **Timeout**: Consumers timeout after the number of seconds defined by the `ConsumerTimeout` attribute or the `DefaultConsumerTimeout` if not set. **Pass the `CancellationToken` to everything your consumer awaits.** A consumer that ignores it is abandoned two seconds after its timeout so its rail can carry on, but it may keep running in the background while the message is retried.

Consumers implement `IConsumer<TPayload>`. The `ConsumeContext` describes the message and this attempt: `MessageId`, `DeduplicationKey`, `Attempt` (starting at 1), `MaxAttempts`, `IsLastAttempt`, `CreatedAt`, `ConsumerName`, `PayloadName` and `TraceId`. Use them for idempotency checks and logging.

Example

```csharp
[ConsumerTimeout(5)] // Consumer timeouts after 5 seconds
[ConsumerAttempts(1)] // Consumer messages moved to poisoned table after 1 failed attempt
public class DeleteUsersPosts : IConsumer<UserDeleted>
{
    private readonly ApplicationDbContext _dbContext;

    public DeleteUsersPosts(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task Consume(UserDeleted message, ConsumeContext context, CancellationToken cancellationToken)
    {
        ...
		await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
```

## Ordering

Messages are taken in the order they became due (`available_after`), but **delivery order is not guaranteed**:

- `available_after` is stored in whole seconds. Messages due in the same second are taken in `id` order, and ids are random, so their order is effectively arbitrary.
- A failed message is retried once its retry delay has passed, after messages that became due before then.
- A delayed message (`Produce(payload, delay)`) is taken when it becomes due, after older messages that were due earlier, and before newer ones that become due later.

Taking messages in due order follows the `(rail_id, available_after)` index, so a fetch locks only the batch it returns and several processors take different batches at the same time.
- Messages in a batch run in parallel by default. `[ConsumerExecutionMode(ConsumerExecutionMode.Sequential)]` only runs one consumer's messages one at a time **within a batch on one processor**. It doesn't order them across batches, retries, rails or app instances.

Design consumers so the order of messages doesn't matter, for example by checking the current state of the data rather than relying on earlier messages having run.

## Consumer Failures 💢

- **Retry Logic**: Messages are retried up to `MaxAttempts` times before they are moved to the `poisoned_messages` table. Add the `[ConsumerAttempts(1)]` attribute to override this per consumer.
- **Backoff**: The first retry waits `AttemptDelay` (default 10 seconds), and each later retry waits twice as long as the one before, up to `MaxAttemptDelay` (default 5 minutes). With the defaults a message is retried after 10, 20, 40 and 80 seconds.
- **Errors**: The error from the most recent failed attempt is stored in `last_error` on both tables, for example `System.InvalidOperationException: ...` or `Timed out after 10 seconds.` Exception messages can contain personal data or secrets, and poisoned messages are kept until you delete them (or `PoisonedMessageRetention` expires them). Set `DescribeError` to control what is stored. It is also what traces get:

  ```csharp
  options.DescribeError = e => e.GetType().FullName; // the type only, never the message
  ```
- **Interrupted processing**: A message is leased while its consumer runs. If the app stops mid-message, the message becomes available again once its consumer timeout plus 30 seconds has passed, and the interrupted attempt counts.
- **Manual Intervention**: Use `IPoisonedMessageService` to count, list, retry or delete poisoned messages. Retrying moves a message back to `consumer_messages` with its attempts reset. Changes are saved immediately.
- **Retention**: Set `PoisonedMessageRetention` (for example `TimeSpan.FromDays(30)`) to delete poisoned messages that old, measured from when they were last due. It runs about once an hour. By default they are kept.
- **Monitoring**: Periodically monitor the `poisoned_messages` table to ensure there are not too many failed messages.

```csharp
public class FailedMessagesController(IPoisonedMessageService poisoned) : ControllerBase
{
    [HttpGet] public Task<IReadOnlyList<PoisonedMessageInfo>> List() => poisoned.List(skip: 0, take: 50);
    [HttpPost("{id}/retry")] public Task<bool> Retry(string id) => poisoned.Retry(id);
    [HttpDelete("{id}")] public Task<bool> Delete(string id) => poisoned.Delete(id);
}
```

## Queue statistics 📊

`IQueueStatisticsService.Read()` returns a snapshot for health checks and dashboards:

- `Available`: messages due now and waiting for a processor
- `Waiting`: messages not yet due (delayed, waiting to retry, or being processed)
- `OldestAvailableAgeSeconds`: how long the longest-waiting due message has been due. If this keeps growing, processors are stuck or falling behind.
- `Poisoned` and `Schedules`: row counts

Counting reads every row of `consumer_messages` (in one query), so the cost grows with the queue, and grows most during a backlog, when health checks matter most. If a health check uses it and is probed every few seconds by several instances, cache the result for a few seconds rather than reading it on every probe.

See [Delivery guarantees](delivery-guarantees.md) for transaction boundaries, ordering and safe replay.
