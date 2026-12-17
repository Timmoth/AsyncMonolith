The demo app is in [`Example`](https://github.com/Timmoth/AsyncMonolith/tree/main/Example). Run `Example.AppHost` (it uses .NET Aspire, so you need Docker for its PostgreSQL database). It has a small Blazor UI for browsing consumer, poisoned and scheduled messages. The UI shows payloads in full and has no authentication, so it is only mapped in the Development environment: add authentication before building anything like it into a real app. The database is created and updated with EF migrations at startup, and kept between runs.

## Orders: a realistic walk-through

`Example.Api/Orders` shows how the outbox pattern is used in practice: an online shop where placing an order, paying for it, emails and shipping are all coordinated through messages.

| Step | Message | Consumers | Shows |
|---|---|---|---|
| `POST /api/orders` saves the order | `OrderPlaced` | `SendOrderConfirmation` | The order and its messages are saved in one transaction, so there's never an order without an email, or an email for an order that wasn't saved |
| …and at the same time | `PaymentDeadlineReached`, delayed by `Orders:PaymentWindow` (15 minutes) | `CancelUnpaidOrder` | Delayed messages. The consumer checks the order's current state, so it does nothing if the order was paid in time |
| `POST /api/orders/{id}/pay` marks it paid | `OrderPaid`, with a deduplication key | `RequestShipment`, `SendReceipt` | One payload, two independent consumers. A repeated payment webhook is harmless |
| Every day at 18:00 UTC | `DailySalesSummaryDue` | `SendDailySalesSummary` | `EnsureSchedule` at startup: one schedule however many instances start |

The consumers also show:

- **Idempotency.** A delivery can be retried. See [Delivery guarantees](guides/delivery-guarantees.md). `SendOrderConfirmation` and `SendReceipt` record each email in `sent_emails` under a key, and `RequestShipment` stores the warehouse's shipment reference, so a retried message doesn't repeat the work.
- **Payloads carry ids, not data.** Consumers load the order when they run, so they act on its current state.
- **Slow external calls.** `RequestShipment` has a 30-second `[ConsumerTimeout]`, passes its `CancellationToken` on, allows 3 `[ConsumerAttempts]`, and runs on its own `[ConsumerRailId(1)]` so it doesn't hold up the emails.

Try it (replace the port with the one the API is listening on):

```bash
# Place an order: an order confirmation email is logged straight away
curl -X POST http://localhost:5000/api/orders -H 'content-type: application/json' \
  -d '{"customerEmail":"ada@example.com","lines":[{"sku":"MUG","quantity":2,"unitPrice":7.5}]}'

# Pay for it: a receipt is logged and the order gets a shipment reference
curl -X POST http://localhost:5000/api/orders/{id}/pay
curl http://localhost:5000/api/orders/{id}
```

Leave an order unpaid and it's cancelled when the payment window closes. Set `Orders__PaymentWindow=00:00:30` to see that sooner.

## Counter and load test

- `GET /api/values` produces a message that's persisted by a consumer, and a schedule adds a value every second.
- Hit `/api/spam?count=1000` to see how quickly AsyncMonolith gets through trivial messages on your system. With 10-message batches and a single processor, they usually take under 10 ms each.
