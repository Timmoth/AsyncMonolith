# Delivery guarantees, ordering and crash recovery

Use this guide before shipping a consumer to answer three questions: which operations are atomic, when a handler may run again, and how to prevent duplicate side effects. It is the authoritative home for delivery guarantees. The [consuming guide](consuming-messages.md) covers the consumer API, and [internals](../internals.md) describes the implementation, but the guarantees below are the ones to design against.

AsyncMonolith provides **at-least-once invocation**, not exactly-once effects and not global FIFO ordering:

- A committed message is not lost because an app instance stops. It stays in `consumer_messages` until a consumer completes it, its attempts run out, or you delete it.
- A consumer may be invoked more than once for the same message, so its side effects may happen more than once unless the consumer protects itself (see [deduplication and idempotency](#deduplication-while-pending-versus-durable-idempotency)).
- Messages may run out of the order they were produced (see [ordering](#ordering)).

## Attempts, invocations and completion

These three are not the same thing:

- **Delivery attempt**: a processor claims a message and commits the claim. Claiming increments `attempts` and leases the message by moving `available_after` to its lease expiry. The attempt number is what `ConsumeContext.Attempt` reports, starting at 1. An attempt is counted at claim time, before the consumer runs, so `attempts` can include attempts where `Consume` was never invoked (for example after a crash).
- **Invocation**: `Consume` is actually called, in its own DI scope, outside any transaction held by the processor.
- **Successful completion**: `Consume` returns without throwing and without timing out, and the processor then records the outcome by deleting the message row. That delete is guarded by the lease: if another processor has claimed the message since, the delete matches nothing, the outcome is recorded as a lost lease, and the other processor's claim is left alone. **Note:** Return from `Consume` is not the worker acknowledgement; the message is only acknowledged (deleted) after `Consume` returns successfully, so a crash or shutdown after `Consume` returns leaves the message undelleted and prone to redelivery.

A failed attempt (the consumer throws, times out, or cannot be resolved or deserialized) is recorded by moving `available_after` to the retry time and storing the error in `last_error`, or by moving the message to `poisoned_messages` if it was the last allowed attempt. The retry delay starts at `AttemptDelay` (default 10 seconds) and doubles each time, up to `MaxAttemptDelay` (default 5 minutes). With the defaults, a message that always fails is waited on for 10, 20, 40 and 80 seconds between its 5 attempts, and the 5th failure poisons it.

Two exceptions to "attempts only go up": a message released because the app is stopping has its attempt decremented again (see the failure table), and a manually replayed poisoned message starts again from zero attempts.

## What is atomic: the business write and `Produce`

`Produce` does not deliver anything. It adds one pending message per consumer of the payload to your `DbContext`, and those rows are only written, in the same transaction as your other changes, when you call `SaveChangesAsync`:

```csharp
order.Cancel();
_dbContext.Orders.Update(order);
await _producerService.Produce(new OrderCancelled()
{
    OrderId = order.Id,
    CancelledAt = _timeProvider.GetUtcNow()
});

// Save changes: the order update and every produced message commit together.
await _dbContext.SaveChangesAsync(cancellationToken);
```

Fan-out happens at `Produce` time, not at delivery time. When you call `Produce`, AsyncMonolith resolves every registered consumer of the payload type and adds one `ConsumerMessage` per consumer to the `DbContext`:

- each consumer gets its own message row and its own `MessageId`;
- all of them share one `DeduplicationKey` (the key you pass, or one generated for this `Produce` call);
- each row stores its consumer's rail, from `[ConsumerRailId]`, at produce time.

From then on the copies are independent messages. Each is claimed, completed, retried and poisoned on its own: one consumer succeeding does not delete another consumer's copy, and one failing does not retry the others.

What a rollback does depends on whether you use an explicit transaction:

- If you never call `SaveChangesAsync`, or it throws, nothing is written: no business change and no message. No consumer can run.
- If you wrap the work in an explicit transaction and roll it back, the business changes and the produced messages are discarded together. A message that was only added to the `DbContext` never becomes visible to a processor.
- If the transaction commits, the business changes and every fanned-out message become visible together.

What is **not** atomic is the other side. A consumer runs outside any transaction held by the processor, in its own scope, so it can use the database freely. Its `SaveChangesAsync`, and any call it makes to another service, commit independently of the processor's completion write that deletes the message afterwards. There is no transaction that spans "consumer side effect" and "message acknowledged", and no transaction that spans your database and a remote service.

## Failure scenarios

Each row states what remains in storage, whether the consumer can be invoked again, and what your application must do. A "lease" below is the claim described above: while a message is leased, `available_after` holds the lease expiry (the consumer timeout plus 30 seconds, longer for messages queued behind others in a sequential batch).

| Scenario | What remains in storage | Another invocation? | What the application must do |
| --- | --- | --- | --- |
| Crash before the producer commit | Nothing. The transaction rolls back, so neither the business change nor any produced message is in the database. | No. There is no message to invoke. | If the operation is still wanted, retry the whole unit of work (business change, `Produce`, `SaveChangesAsync`). A crash part-way through committing can leave you unsure whether the commit happened; check the stored business state before retrying, and use a deduplication key if retrying must not produce a second message while the first is pending. |
| Crash after claim, before the consumer finishes | The message row in `consumer_messages`, with `attempts` already incremented and `available_after` at the lease expiry. `last_error` is unchanged. | Yes, after the lease expires, any processor on the message's rail can claim it and invoke the consumer again. The crashed attempt counts, even if `Consume` never ran or ran only part-way. | Assume the consumer may or may not have made progress before the crash. Make the handler idempotent and honour the `CancellationToken`, and use logs or traces for the `MessageId` to find out how far it got. The exception is the last attempt: see "attempts exhausted". |
| Crash after a side effect, before acknowledgement | The side effect remains, because it committed independently: a local write the consumer saved, or a call to a remote service that already happened. The message row also remains, still leased, because the completion write that deletes it never ran. | Yes, after the lease expires. The consumer will be invoked again and, without protection, will repeat the side effect. | This is the duplicate window to design for. Return from `Consume` is not the worker acknowledgement; the message delete happens afterwards. Protect the local update with a durable receipt (below), and pass a stable key to remote calls that support idempotency so the remote side can refuse a repeat. If the remote service cannot dedupe, a duplicate effect is possible and must be reconciled there. |
| Graceful shutdown | A message whose consumer stopped because the app is stopping, and any claimed message that had not started yet (including the rest of a sequential group), is **released**: `available_after` is restored to when it was due and `attempts` is decremented, so it is due again at once and the attempt is not counted. A consumer that finishes its work normally while stopping has its outcome recorded as usual (deleted on success, retried or poisoned on failure), except that a consumer already abandoned after its timeout records a failure when it eventually stops, even if its work then succeeds. A consumer that is still running when the shutdown timeout runs out stays leased, with its attempt counted. | Yes, for released messages immediately, by this or another instance; for a still-running consumer, after its lease expires. | Pass the `CancellationToken` to everything the consumer awaits, so stopping releases the message instead of failing it. Do not treat a shutdown cancellation as a consumer failure in your own code. Work a consumer had already saved before stopping stays saved, so a released message can still repeat a side effect that was committed before the token was checked. |
| Lease expiry | The message row, unchanged, with `available_after` in the past. Nothing in storage marks it as failed. | Yes. Any processor on the rail that claims it increments `attempts` and invokes the consumer again. If the original invocation is still running (it ignored its token, or its process was paused), the two can run at the same time. | Keep consumers inside their timeout and honour the token. Watch for the "Lost the lease on message" warning and the `leaselost` metric outcome: they mean a completion was discarded because another processor took over, so the handler may have run twice. See also clock skew under [ordering](#ordering). |
| Consumer throws, times out or is abandoned | The failure is recorded once the attempt ends: `last_error` set and `available_after` moved to the retry time, or the message moved to `poisoned_messages` on the last attempt. A consumer that ignores its cancellation token is abandoned about 2 seconds after its timeout; its message then stays leased while it keeps running, and the failure is only recorded when it actually stops. | Yes, after the retry delay, unless that was the last attempt. An abandoned consumer that is still running when the lease expires can overlap with the retry, as in the lease-expiry row. | Pass the token to everything awaited, and size `[ConsumerTimeout]` above the consumer's normal running time. Expect the side effects of a failed attempt to have happened anyway (for example a save that committed before a later line threw), so retries must be able to repeat the handler safely. |
| Attempts exhausted | Two ways to get here, same storage. If the last attempt fails normally, the message is moved to `poisoned_messages` in one transaction (deleted from `consumer_messages`, inserted as poisoned with its payload, attempts, deduplication key and last error). If the last attempt was claimed but its outcome was never recorded (a crash, or the outcome could not be saved), the row stays in `consumer_messages` until the lease expires; the next processor to claim it finds the attempts already used up, does **not** invoke the consumer, and poisons it with an error saying processing did not complete. | No automatic invocation either way. | Monitor `poisoned_messages` and alert on it. Read `last_error` (set `DescribeError` if raw exception messages may contain personal data or secrets), fix the cause, then replay or delete the message. Do not assume a poisoned message's side effects never ran: earlier attempts may have applied them. |
| Manual replay | `IPoisonedMessageService.Retry(id)` (or `RetryAll()`) moves the poisoned row back into `consumer_messages`, due immediately, with `attempts` reset to 0, keeping the same `MessageId`, `DeduplicationKey` and payload. If a pending message with the same deduplication key for the same consumer already exists (produced again after this one was poisoned), the poisoned copy is deleted instead of being queued a second time; `RetryAll` also keeps only the newest of several poisoned copies with the same key and counts only the ones actually re-queued. | Yes. It is a new cycle of attempts (`Attempt` starts again at 1) for a message with the same ids. | Replay only after fixing the cause, and check receipts and remote state first: replay re-runs the handler, it does not undo anything earlier attempts did. A receipt keyed on the same stable business key will make the replayed handler skip work it already completed, which is usually what you want. Delete the poisoned message instead if it should never run. |

## Ordering

Messages are **taken** in due order, but delivery order is not guaranteed. Design consumers so the order messages arrive in does not matter, for example by checking the current state of the data rather than relying on earlier messages having run.

- **Due order.** Processors fetch messages with `available_after` at or before now, ordered by `available_after` and then `id`. That ordering follows the `(rail_id, available_after)` index, so a fetch locks only the batch it returns and several processors can claim different batches at the same time.
- **Same-second ties are arbitrary.** Times are stored in whole seconds, and message ids are random, so messages due in the same second are taken in an effectively arbitrary `id` order. Creation order is not preserved.
- **Parallel by default.** Within a batch, messages for one consumer run concurrently, and different consumers in the same batch also run concurrently. A processor waits for its whole batch before claiming the next one, so a slow consumer delays the next batch on its rail.
- **Sequential mode is a concurrency limit, not FIFO.** `[ConsumerExecutionMode(ConsumerExecutionMode.Sequential)]` runs one consumer's messages one at a time **within a batch, on one processor**, in the order they were claimed, with leases extended for their queue position and renewed before each later message starts. It orders nothing across batches, rails, retries or app instances: a message in the next batch, on another rail, or on another instance can run at any time relative to it.
- **Rails.** Each rail (`[ConsumerRailId]`) has its own processor per app instance, and a message's rail is stored when it is produced. Rails run independently, so there is no ordering between them, and a slow consumer on one rail does not hold up another. See [changing messages](changing-messages.md) for what happens to pending messages when a consumer moves rail.
- **Retries and delays reorder.** A failed message is not available again until its retry delay passes, so messages that become due in the meantime run before it. A delayed message runs when it becomes due, after everything that was due earlier and before what becomes due later. Producing the same payload with different delays therefore does not deliver in production order.
- **Multiple instances.** Every instance runs a processor per rail against the same tables. A claim is conditional on the message being unchanged since it was read (and, on PostgreSQL, SQL Server, MySQL, MariaDB and Oracle, fetchers lock rows and skip locked ones), so under normal clocks a message is claimed by one processor at a time and batches on different instances are disjoint. Different messages still run concurrently across instances, in whatever order the instances claim them. There is no global FIFO.
- **Clock skew (#24).** Due times, leases and retry times are taken from each app instance's own clock (`TimeProvider`), not the database's, and producer clocks stamp `created_at` and `available_after` too. An instance whose clock runs more than about 30 seconds ahead of another's can treat a message the other has leased as expired and run it a second time, possibly at the same time; an instance behind its peers starts delayed and retrying messages late, and leases it grants expire sooner in real time for the others. Keep instances synchronised (NTP is the default on most hosts and containers, and be careful with VMs or containers resumed from suspend). A lost lease from skew is logged as a warning and recorded with the `leaselost` metric outcome, like the real lease-expiry case above.

## Deduplication while pending versus durable idempotency

These sound alike and do different jobs. Deduplication is a producer-side filter on messages that have not been delivered yet. Idempotency is a consumer-side property you build yourself. Neither one, alone, makes side effects exactly-once.

### Pending-message deduplication

Passing a `deduplicationKey` to `Produce` applies only while a matching message is pending:

- The key is stored in the `insert_id` column, with a unique index on `(insert_id, consumer_type)`. While a saved message (or one already added to the same `DbContext`) with that key is pending for a consumer, `Produce` skips that consumer. Other consumers of the same payload without a pending copy still get one.
- Two producers racing with the same key in separate transactions can both pass the check. The unique index then stops the second `SaveChangesAsync` with a `DbUpdateException`, rolling back that whole transaction, business changes included.
- Once the pending message has been consumed or poisoned, the same key is accepted again. The key is not kept as a permanent record of what was processed.

So deduplication answers "is this already queued?", never "has this already been handled?".

### Durable consumer idempotency

Because a consumer can run again after its side effects (see the failure table), the consumer itself must make repeating it harmless. The usual tools, in order of strength for local data:

- check the current business state before applying a change (for example return early if the order is already cancelled);
- record a **receipt** of the handled message in your own table, with a unique constraint, in the same transaction as the business update (below);
- pass a stable key to the remote service for external calls, if it supports idempotency keys, or query the remote service by that key before repeating a call.

A receipt lasts as long as you keep it, including across acknowledgement, replay and re-production, depending on how its key is chosen. That is the difference from deduplication: it survives after the message itself is gone.

### `MessageId` versus `DeduplicationKey`

`ConsumeContext` exposes both. They are not interchangeable:

| | `MessageId` | `DeduplicationKey` |
| --- | --- | --- |
| What it is | The id of this consumer's message row. | The key the producer passed to `Produce`, or a generated key when none was passed. Stored in `insert_id`. |
| Scope | Unique per consumer: each consumer of a payload gets a different `MessageId` for one `Produce`. | Shared by all consumers of one `Produce` (and, for `ProduceList`, shared per payload item). |
| Across retries and manual replay | Same, because it is the same row. | Same, because it is the same row. |
| Across a fresh `Produce` of the same logical event | New id. | New generated key, unless the producer passes the same key again (which is only accepted once no pending copy remains). |
| Good for | Logging and tracing one consumer's copy; a local receipt key for that copy. | Correlating the fanned-out copies of one `Produce`; the producer's pending-deduplication; a receipt or external key **only if the producer chose it to mean something stable**. |

### Choosing a stable business key

A key used to suppress duplicates must be the same on every redelivery of the same logical operation, and different for different operations. Build it from the business identity in the payload, namespaced by the operation:

```csharp
// Same on every attempt, replay and re-production for this order's cancellation
// email; different for every other order and operation.
var key = $"send-order-cancelled-email:{message.OrderId}";
```

Do not put the attempt number, a timestamp, a fresh random id, or `context.Attempt` in it: those change between invocations. `MessageId` is stable for one consumer's copy of one stored message, but differs between consumers of the same payload and after a fresh `Produce`, so prefer a payload-derived key when the duplicate you fear could arrive as a new message or be sent to a remote service. If the payload has no natural identity, make the producer supply one as the deduplication key at `Produce` time (for example `user:{userId}`) and use `context.DeduplicationKey` in the consumer; a generated deduplication key only identifies that one `Produce` call, so it cannot recognise a later re-production of the same event.

Use the same string as the local receipt key and as the key passed to the remote service. Sharing one key is what lets you reconcile "did I already do this?" on both sides.

### Transactional receipt example

For a local business update, record the receipt and the update in one transaction, guarded by a unique constraint. The `AnyAsync` check is only a fast path; the constraint is what makes concurrent duplicates safe, because two invocations can both pass the check (for example after a lease expires while the first is still running), but only one `SaveChangesAsync` can insert the receipt:

```csharp
public class ProcessedMessageReceipt
{
    public required string Key { get; set; }
    public required DateTimeOffset ProcessedAt { get; set; }
}

// In OnModelCreating, alongside ConfigureAsyncMonolith():
modelBuilder.Entity<ProcessedMessageReceipt>()
    .HasKey(r => r.Key); // a primary key is a unique constraint
```

```csharp
public async Task Consume(OrderCancelled message, ConsumeContext context, CancellationToken cancellationToken)
{
    var key = $"cancel-order:{message.OrderId}";

    if (await _dbContext.ProcessedMessageReceipts
            .AnyAsync(r => r.Key == key, cancellationToken))
    {
        return; // Already applied by an earlier attempt.
    }

    var order = await _dbContext.Orders
        .SingleAsync(o => o.Id == message.OrderId, cancellationToken);
    order.Status = "cancelled";

    _dbContext.ProcessedMessageReceipts.Add(new ProcessedMessageReceipt
    {
        Key = key,
        ProcessedAt = _timeProvider.GetUtcNow()
    });

    // Receipt and business update commit together, or not at all. A concurrent
    // duplicate that loses the race gets a DbUpdateException here, which counts
    // as a failed attempt; the retry then finds the receipt above and succeeds.
    await _dbContext.SaveChangesAsync(cancellationToken);
}
```

Why this alone cannot protect a remote service: the receipt and the business update are in your transaction, but the remote service is not. It cannot see the receipt, it does not join your transaction, and nothing rolls its effects back when your transaction does. Both orderings have a crash window:

- **Receipt first, then the remote call.** If the app crashes after the receipt commits but before the call, the redelivery finds the receipt and skips the call, so the remote effect never happens.
- **Remote call first, then the receipt.** If the app crashes after the call but before the receipt commits, the redelivery finds no receipt and repeats the call.

There is no ordering of a local commit and a remote call that is exactly-once on both sides. To protect the remote side, combine the receipt with something on the far side: pass the same stable key as the remote service's idempotency key if it has one, record the remote result (such as its id) on the receipt in a second save and treat "receipt without a result" as "unknown, check remotely first", or query the remote service by the key to learn whether the call already landed. If the remote service offers none of these, model the duplicate as possible: make the remote operation itself repeatable (for example setting a state rather than adding a charge), or reconcile duplicates manually after the fact.

The [demo app](../demo.md) uses the related record-after-the-call form for email: `SendOrderConfirmation` and `SendReceipt` record each email in `sent_emails` under a key such as `order-confirmation:{OrderId}`, after sending it. The comment there states the remaining window plainly: if the app stops between sending and saving, the email is sent again on retry, unless the email provider accepts that key as an idempotency key.

## Before shipping a consumer

- Assume the handler runs at least once, and possibly more than once, possibly concurrently with itself after a lease expiry or an abandoned timeout. Make it idempotent before relying on retries.
- Honour the `CancellationToken` everywhere, and set `[ConsumerTimeout]` comfortably above the normal running time.
- Do not depend on message order across batches, rails, retries, delays or instances. Sequential mode only limits concurrency within one batch on one processor.
- Protect local updates with a durable receipt keyed on a stable business key, and pass the same key to remote calls that support it. Pending deduplication alone stops nothing after the message has been consumed.
- Alert on the poisoned message count and on lost leases, keep instance clocks synchronised, and have a replay plan: fix the cause, check what earlier attempts already did, then retry or delete.
