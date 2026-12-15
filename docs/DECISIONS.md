# Design decisions

Why Hookstead is built the way it is, what else was considered, and what would change at a larger scale.
Each section ends with the questions a reviewer or interviewer is likely to ask.

## 1. Verify, store, answer 200, process later

**Decision.** `POST /webhooks/stripe` does only three things: read the raw body (max 256 KB), verify the signature,
insert into `inbox_events`. Business logic runs in `InboxProcessor`, a background service.

**Why.** Stripe asks for a fast 2xx before any complex logic and retries when it does not get one. If the handler did
the work inline, a slow database or a bug would turn into timeouts, then retries, then more load. Storing first also
means no event is lost when the process dies right after answering.

**Alternatives.** Process inline (simplest, fails under load); push to a broker (RabbitMQ, Azure Service Bus) instead of
a table (see 4).

**Questions.** *What if the insert succeeds but the response is lost?* Stripe retries, the insert hits `ON CONFLICT`,
the endpoint answers 200 with `duplicate: true`. *Why read the raw body yourself?* The HMAC is over the exact bytes
Stripe sent; model binding and re-serialising would change them.

## 2. Idempotency: inbox keyed by Stripe's event id

**Decision.** `inbox_events.id` is the Stripe event id (`evt_...`), written with
`INSERT ... ON CONFLICT (id) DO NOTHING`.

**Why.** Stripe delivers at least once. A "check, then insert" has a race: two copies arriving together both pass the
check. A unique key plus `ON CONFLICT` makes the database decide, atomically. The integration tests send ten parallel
copies of one event and expect exactly one stored row and one notification.

**Alternatives.** A Redis "seen" set (another system, and it can expire before Stripe stops retrying); idempotency at the
order level only (does not protect events that do not change orders).

## 3. Out-of-order events: a state machine that can say "not yet"

**Decision.** `PaymentStateMachine.Apply` returns one of four outcomes: `Applied`, `Ignored` (stale or irrelevant),
`RetryLater` (came too early, e.g. a refund before its payment) or `Rejected` (can never apply: unknown order, amount or
currency mismatch). `RetryLater` reschedules the event with exponential backoff and jitter; after `MaxAttempts` (8) it is
dead-lettered.

**Why.** Stripe does not guarantee order. Sorting by `created` is not enough: it has one-second resolution and events
for one payment are often created in the same second. The state machine encodes what each state can accept, so the
final state is the same for every delivery order. The chaos test checks exactly that.

**Alternatives.** Stripe's own suggestion is to treat the event as a hint and fetch the current object from the API.
That is the most robust option for complex objects, but it costs an API call per event, needs a secret API key and
runs into rate limits during bursts. For three event types, a state machine is cheaper and easy to test. With more event
types, fetching the object is what I would add.

**Questions.** *Why is the state machine a pure function?* No database or clock inside (time is passed in), so every
transition has a plain unit test. *What does "stale" mean?* For example `payment_failed` after the order is already
paid: the customer retried and succeeded, so the failure is ignored.

## 4. A PostgreSQL table as the queue (`FOR UPDATE SKIP LOCKED`)

**Decision.** Workers claim the next due row with `SELECT ... FOR UPDATE SKIP LOCKED LIMIT 1` inside a transaction.
Any number of API instances can run against one database.

**Why.** The event, the order change, the event status and the outbox message must commit **together**. With the queue
in the same database that is one local transaction. A broker would need its own outbox to stay consistent, which is
more moving parts for a small service. `SKIP LOCKED` means workers never wait on each other's rows. An index on
`(status, next_attempt_at)` keeps the claim query cheap.

**When to change.** Very high volume, many consumers of the same events, or fan-out to other services: then publish from
the outbox to a broker and keep this table as the inbox only.

**Questions.** *What happens if a worker crashes mid-event?* The transaction rolls back, the row lock is released and the
event is claimed again. *Why one event per transaction?* A failure affects one event only, and the lock on the order
row is held for milliseconds.

## 5. Two workers, one order: row lock plus `xmin`

**Decision.** The processor loads the order with `SELECT *, xmin FROM orders ... FOR UPDATE`. EF Core also maps
PostgreSQL's `xmin` as a concurrency token.

**Why.** Two events for the same order (say, `succeeded` and `refunded`) can be claimed by two workers at the same time,
because `SKIP LOCKED` works on inbox rows, not orders. The `FOR UPDATE` on the order serialises them. `xmin` is a
backstop: if anything ever updates the order without the lock, `SaveChanges` throws `DbUpdateConcurrencyException` and
the event is retried instead of overwriting a newer state.

## 6. Transactional outbox for notifications

**Decision.** When an order changes, an `outbox_messages` row is inserted in the same transaction. `OutboxDispatcher`
sends it later, signed (`Hookstead-Signature: t=...,v1=...`), with retries and a `Webhook-Id` header.

**Why.** "Update the database, then call the other service" is a dual write: if the call fails or the process dies in
between, the order is paid and nobody is told. The outbox makes the notification part of the same commit. Delivery is
at least once, so receivers deduplicate on `Webhook-Id`, the same contract Stripe gives us.

## 7. Dead letters and replay instead of endless retries

**Decision.** After `MaxAttempts`, or when an event can never apply, it becomes `DeadLettered` with the reason.
`GET /admin/inbox?status=deadlettered` lists them; `POST /admin/inbox/{id}/replay` puts one back in the queue.

**Why.** Endless retries hide problems and waste work. A human or an alert should look at an amount mismatch. Replay
covers the common fix: correct the data or deploy a fix, then process the event again.

## 8. Signature checking details

- HMAC-SHA256 over `"{timestamp}.{body}"`, compared with `CryptographicOperations.FixedTimeEquals`, so the comparison
  time does not leak how many bytes matched.
- Timestamps older than 5 minutes are rejected, which stops replays of captured requests.
- Several secrets are accepted at once, so the endpoint secret can be rotated without downtime.
- The unit tests check the scheme against an HMAC computed independently, not against the code under test.

## 9. What was left out on purpose

- **No broker, no Aspire.** One API and one database is enough to show the patterns and is what most small clients run.
- **No Stripe SDK.** Parsing three event types with `System.Text.Json` keeps the logic visible; the SDK's
  `EventUtility.ConstructEvent` would replace `WebhookSignature` in a real project.
- **Creating payments, emails, multi-currency accounting.** The notification webhook is where they would plug in.

## How it is proven

- 29 tests, including PostgreSQL 17 through Testcontainers and two API instances on one database.
- `hookstead-chaos`: thousands of shuffled, duplicated, parallel deliveries, then every order is checked. Numbers in
  [BENCHMARKS.md](BENCHMARKS.md).
