# Delivery guarantees

AsyncMonolith stores one pending row for each registered consumer of a produced payload. An invocation may run more than once. A message can also exhaust its attempt budget before a handler finishes. Use the transaction and idempotency boundaries below when deciding whether a business operation can safely be retried.

## Commit application data and messages together

Resolve the producer and application DbContext from the same DI scope. The producer adds the fan-out rows to that context. A single relational SaveChanges commits them with your application's changes.

```csharp
db.Orders.Add(order);
await producer.Produce(new OrderPlaced(order.Id), cancellationToken: token);
await db.SaveChangesAsync(token);
```

Here OrderPlaced is an application payload implementing IConsumerPayload. With an explicit transaction, the work becomes durable at transaction commit. Changes in another context, HTTP calls and writes to another database are outside this boundary.

## Failure and recovery

| When the worker or application stops | What remains durable | What the application should expect |
| --- | --- | --- |
| Before the producer transaction commits | Neither the order nor its fan-out rows | Retry the application command with its own idempotency key. |
| After commit, before claim | One pending row per target consumer | Each eligible rail can claim its rows. |
| After claim, before acknowledgement | A row with its attempt counted and a lease deadline | Another worker can take over at expiry. An earlier invocation may still be running. |
| After a side effect, before acknowledgement | The effect and the leased row | Expect the same message ID again if attempts remain; an exhausted delivery is moved to the poison queue instead, without another invocation. Protect the effect against duplicates. Returning successfully from the consumer is not the worker acknowledgement: the worker deletes the leased row only afterwards, so a crash between that return and the delete can still redeliver unless that was the final attempt, in which case the exhausted delivery is moved to the poison queue without another invocation. |
| Handler fails and attempts remain | A pending row with a retry time | Expect another attempt after backoff. |
| Graceful shutdown cancels an attempt or skips queued work | A released row with the claim's attempt undone when release succeeds | Another worker can claim it immediately. An unfinished release recovers by lease expiry. |
| Last attempt fails, or its worker disappears | A poison row after failure handling or recovery of the expired final claim | Inspect the failure. Exhausted claims are moved without another invocation. |
| Operator replays a poison row | A pending row with reset attempts, unless a matching pending message supersedes it | A previous attempt may already have performed its side effect. Keep receipts through the replay window. |

## Ordering and clocks

Sequential mode serializes a consumer's group **within one batch on one processor**. Multiple instances, separate rails and retries can overlap or reorder work. If business order matters, use an aggregate version and validate it transactionally. By default workers use their own clocks. Keep hosts synchronized or enable the [shared worker clock](../warnings.md#shared-worker-clock). Clock synchronization alone cannot prevent redelivery after a crash.

## Idempotent side effects

Producer deduplication checks pending deliveries for the key and consumer. Once the pending row is gone, the same key can be produced again. ConsumeContext.MessageId identifies one consumer delivery across attempts. ConsumeContext.DeduplicationKey is shared by recipients of one publication. For two independently produced messages representing the same business action, use a stable domain key such as an order and payment operation ID.

For a local business effect, give your application's receipt table a unique key. The following SQLite transaction uses the delivery ID as its primary key and applies the local change only when inserting the receipt succeeds.

```csharp
await using var tx = await db.Database.BeginTransactionAsync(token);
var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
    $"INSERT INTO receipts (message_id) VALUES ({context.MessageId}) ON CONFLICT(message_id) DO NOTHING", token);
if (inserted == 1)
{
    order.MarkPaid();
    await db.SaveChangesAsync(token);
}
await tx.CommitAsync(token);
```

Load the tracked order in this unit of work. Other database engines need their equivalent atomic insert. Retain receipts for as long as redelivery or operator replay is possible. For remote payments, pass the same business operation key on every call and verify the remote service's retention and duplicate-response semantics. A local receipt alone cannot atomically commit a remote charge.

## Verification

The [test guide](../tests.md) explains how to run the SQLite and provider suites. ProducerBehaviourTests covers transaction rollback. ConsumerProcessingTests, MultipleInstanceTests, RobustnessTests and LifecycleRecoveryTests exercise lease expiry, stale ownership, shutdown and recovery.
