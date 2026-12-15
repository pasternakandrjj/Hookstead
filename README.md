# Hookstead

[![CI](https://github.com/pasternakandrjj/Hookstead/actions/workflows/ci.yml/badge.svg)](https://github.com/pasternakandrjj/Hookstead/actions/workflows/ci.yml)

A Stripe webhook receiver in ASP.NET Core (.NET 10) and PostgreSQL that stays correct when webhooks behave the way they
really do: delivered twice, out of order, in parallel, while your own service is being redeployed.

Most payment integrations work in the demo and break in production, because Stripe does not promise to deliver an event
once or in order. Hookstead is a small, readable reference for the patterns that fix that:

| Problem | What Hookstead does |
|---|---|
| Forged or replayed requests | Verifies the `Stripe-Signature` HMAC in constant time, rejects timestamps older than 5 minutes, accepts several secrets during rotation |
| Slow handlers cause Stripe timeouts and retries | Verify, store, answer `200` fast. Processing happens in the background |
| Duplicate deliveries | **Inbox** table keyed by Stripe's event id, `INSERT ... ON CONFLICT DO NOTHING` |
| Events out of order (refund before payment) | A state machine that ignores stale events and **retries** events that came too early, with exponential backoff |
| Two workers, one order | Rows claimed with `FOR UPDATE SKIP LOCKED`, the order row locked while it changes, `xmin` optimistic concurrency as a backstop |
| Lost notifications ("paid in DB, email never sent") | **Transactional outbox**: the order change and the notification commit together; a dispatcher sends signed webhooks with retries |
| Events that can never apply (amount mismatch, double charge) | **Dead-letter** status with the reason, an admin endpoint to list and replay them |

**Measured** on a 4-vCPU VM ([details](docs/BENCHMARKS.md)): about **2,000 webhooks answered per second**, p99 under
40 ms, and **2000/2000 orders correct** after 4,000+ shuffled deliveries with ~30% duplicates.
Why each piece is built this way, and the alternatives: [docs/DECISIONS.md](docs/DECISIONS.md).

## How it fits together

```mermaid
flowchart LR
    Stripe([Stripe]) -- "POST /webhooks/stripe" --> Verify{"verify<br/>signature"}
    Verify -- bad --> R400["400"]
    Verify -- ok --> Inbox[("inbox_events<br/>unique event id")]
    Inbox --> Ack["200 OK"]
    Inbox -- "FOR UPDATE SKIP LOCKED" --> Proc["InboxProcessor<br/>(any number of instances)"]
    Proc -- "one transaction" --> Orders[("orders<br/>row lock + xmin")]
    Proc -- "same transaction" --> Outbox[("outbox_messages")]
    Proc -. "too early: retry with backoff<br/>never applies: dead-letter" .-> Inbox
    Outbox --> Disp["OutboxDispatcher"]
    Disp -- "signed POST, retries,<br/>Webhook-Id" --> Svc([your service])
```

Order states: `Pending → Paid → PartiallyRefunded → Refunded`, and `Pending → PaymentFailed → Paid` when the customer
retries. Handled events: `payment_intent.succeeded`, `payment_intent.payment_failed`, `charge.refunded`. Anything else
is stored and marked `Ignored`.

## Run it

Requirements: Docker, and the .NET 10 SDK for the tests and the chaos tool.

```bash
# .env next to compose.yaml (git-ignored):
#   POSTGRES_PASSWORD=...
#   STRIPE_WEBHOOK_SECRET=whsec_...   (from `stripe listen`, or any 16+ characters for the chaos tool)
#   ADMIN_API_KEY=...
docker compose up -d --build
curl http://localhost:5080/health
```

### With real Stripe test-mode events

```bash
stripe listen --forward-to localhost:5080/webhooks/stripe     # prints the whsec_... secret for .env

curl -X POST localhost:5080/orders -H "Content-Type: application/json" -d '{"amountMinor":2000,"currency":"usd"}'
stripe trigger payment_intent.succeeded --add payment_intent:metadata.order_id=<order id>
curl localhost:5080/orders/<order id>
```

`stripe trigger` creates a 20.00 USD payment intent, so the order above matches it.

### Chaos test against a running instance

```bash
export HOOKSTEAD_STRIPE_SECRET=<same secret as the API>
dotnet run --project src/Hookstead.Chaos -- --url http://localhost:5080 --orders 300 --duplicates 0.3 --concurrency 16
```

It prints the delivery rate, p50/p95/p99 answer time and the final check:

```text
Webhook answers: 1913/s, p50 7.2 ms, p95 16.8 ms, p99 27.5 ms
Orders correct: 2000/2000 (settled in 16.5s)
PASS
```

It creates orders, builds the events a real payment flow produces (failed attempts, success, partial and full refunds),
sends them shuffled, with duplicates and in parallel, then checks every order's final state. Point it at any webhook
endpoint that uses the same signature scheme to see how that one copes.

## API

| Endpoint | Purpose |
|---|---|
| `POST /webhooks/stripe` | Stripe endpoint |
| `POST /orders` | Create an order (`amountMinor`, `currency`) |
| `GET /orders/{id}` | Order state |
| `GET /admin/inbox?status=deadlettered` | Recent inbox events (header `X-Admin-Key`) |
| `POST /admin/inbox/{id}/replay` | Put an event back in the queue |
| `GET /admin/stats` | Counts per status |
| `GET /health` | Database health check |

Outgoing notifications carry `Webhook-Id` (deduplicate on it, delivery is at least once) and
`Hookstead-Signature: t=...,v1=...` (HMAC-SHA256 of `t.body` with `Notifications:Secret`).

## Configuration

| Key | Default | Notes |
|---|---|---|
| `ConnectionStrings:Hookstead` | | PostgreSQL |
| `Hookstead:StripeWebhookSecrets:0..n` | | Required. Several while rotating |
| `Hookstead:AdminApiKey` | empty | Admin endpoints answer 401 while empty |
| `Hookstead:MigrateOnStartup` | `true` | Applies EF Core migrations at start |
| `Hookstead:Processing:MaxAttempts` | `8` | Then the event is dead-lettered |
| `Hookstead:Processing:BaseRetryDelay` / `MaxRetryDelay` | `5s` / `30m` | Exponential backoff with jitter |
| `Hookstead:Notifications:Url` / `Secret` | empty | Outbox is only dispatched when the URL is set |

Secrets belong in environment variables or user secrets, never in `appsettings.json`.

## Tests

```bash
dotnet test
```

Unit tests cover the signature scheme (checked against an HMAC computed independently), the state machine and the
backoff. Integration tests start PostgreSQL 17 with Testcontainers (Docker needed) and run the real API through
`WebApplicationFactory`: bad signatures, ten parallel copies of one event, a refund that arrives before its payment,
dead-letter and replay, notification retries, and a chaos run with **two API instances on one database**, 40% duplicate
deliveries and shuffled order, which must end with every order correct and exactly one `order.paid` notification each.

## Benchmarks

```bash
dotnet run -c Release --project benchmarks/Hookstead.Benchmarks -- --filter '*'
```

Signature check, JSON parse and state machine together cost about 8.5 µs of CPU per webhook. See
[docs/BENCHMARKS.md](docs/BENCHMARKS.md).

## Not in scope

Creating payments (the Stripe API side), multi-currency accounting, customer emails. The notification webhook is where
those would plug in.

## License

MIT
