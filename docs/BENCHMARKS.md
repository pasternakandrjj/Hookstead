# Benchmarks

All numbers below come from real runs on **one 4-vCPU cloud VM** (Intel Xeon @ 2.30 GHz, 16 GB RAM, Linux, .NET 10,
PostgreSQL 17 in Docker on the same machine). The load generator, the API and the database shared those 4 cores,
so on other hardware the numbers will differ. Measured 15 Dec 2026.

## End to end: chaos run under load

API published in Release (`dotnet publish -c Release`), one instance, log level Warning. Then:

```bash
export HOOKSTEAD_STRIPE_SECRET=<the API's webhook secret>
dotnet run -c Release --project src/Hookstead.Chaos -- --url http://127.0.0.1:5080 --orders 2000 --duplicates 0.3 --concurrency 16 --timeout 180
```

Each delivery is a signed HTTP request with a real-shaped event, shuffled, ~30% duplicated.

| Concurrent senders | Deliveries (duplicates) | Answered per second | p50 | p95 | p99 | Orders correct | All settled after |
|---|---|---|---|---|---|---|---|
| 16 | 4,281 (1,031) | **1,913/s** | 7.2 ms | 16.8 ms | 27.5 ms | **2000/2000** | 16.5 s |
| 32 | 4,101 (941) | **2,122/s** | 13.8 ms | 26.2 ms | 36.1 ms | **2000/2000** | 16.0 s |

How to read it:

- "Answered per second" and the percentiles are what Stripe sees: verify, insert into the inbox, `200 OK`. Every
  delivery was accepted, none rejected.
- "All settled after" is the time from the last delivery until every order had its expected final state. It is not
  pure processing speed: events that arrived too early (a refund before its payment) wait for their retry
  (`BaseRetryDelay` 5 s, with backoff), and the checker polls all 2,000 orders every half second.

## CPU cost per webhook (BenchmarkDotNet)

```bash
dotnet run -c Release --project benchmarks/Hookstead.Benchmarks -- --filter '*'
```

2.8 KB event shaped like a real `payment_intent.succeeded`.

| Step | Mean | Allocated |
|---|---|---|
| Verify `Stripe-Signature` | 3.96 µs | 7.9 KB |
| Verify during secret rotation (2nd of 2 secrets matches) | 8.00 µs | 15.2 KB |
| Parse event JSON | 4.08 µs | 4.0 KB |
| Apply `payment_intent.succeeded` (state machine) | 0.41 µs | 304 B |

Together about 8.5 µs of CPU per webhook, so the cost per request is almost all database round trips, which is
what the end-to-end numbers measure.
