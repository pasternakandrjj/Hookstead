using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hookstead.Api.Signatures;

namespace Hookstead.Chaos;

public sealed record ChaosOptions(int Orders = 100, double Duplicates = 0.3, bool Shuffle = true, int Concurrency = 8, int Seed = 1, TimeSpan? SettleTimeout = null);

/// <summary>What an order should look like once every event is applied, whatever the delivery order.</summary>
public sealed record ExpectedOrder(Guid Id, string Status, long RefundedMinor, string? PaymentIntentId);

public sealed record ChaosReport(int Orders, int UniqueEvents, int Deliveries, int Duplicates, int Accepted, int Rejected, int Correct, IReadOnlyList<string> Mismatches, TimeSpan SendTime, TimeSpan SettleTime, double[] AckMilliseconds)
{
    public bool Passed => Rejected == 0 && Correct == Orders;

    /// <summary>Webhook deliveries answered per second while sending.</summary>
    public double DeliveriesPerSecond => Deliveries / Math.Max(SendTime.TotalSeconds, 1e-9);

    /// <summary>Time from sending a delivery to its HTTP answer, at the given percentile (0-100).</summary>
    public double AckPercentile(double percentile)
    {
        if (AckMilliseconds.Length == 0) return 0;
        var sorted = AckMilliseconds.Order().ToArray();
        var rank = (int)Math.Ceiling(percentile / 100 * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }
}

/// <summary>
/// Creates orders, builds the Stripe events a real payment flow would send (failed attempts, success, partial and
/// full refunds), then delivers them with duplicates, in random order and in parallel, the way webhooks behave in
/// production. Finally it polls the orders until they reach the expected state or the timeout passes.
/// </summary>
public sealed class ChaosRun(HttpClient http, string secret)
{
    public async Task<ChaosReport> RunAsync(ChaosOptions o, Action<string>? progress = null, CancellationToken ct = default)
    {
        var rng = new Random(o.Seed);
        var runId = Guid.NewGuid().ToString("N")[..8];
        var expected = new List<ExpectedOrder>();
        var events = new List<string>();
        var clock = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;

        for (var i = 0; i < o.Orders; i++)
        {
            var amount = rng.Next(5, 200) * 100L;
            var created = await http.PostAsJsonAsync("/orders", new { amountMinor = amount, currency = "eur" }, ct);
            created.EnsureSuccessStatusCode();
            var orderId = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
            var pi = $"pi_chaos_{runId}_{i}";
            var t = clock + i * 10;

            string Evt(string type, JsonObject obj) => new JsonObject
            {
                ["id"] = $"evt_{runId}_{events.Count}",
                ["object"] = "event",
                ["type"] = type,
                ["created"] = t++,
                ["livemode"] = false,
                ["data"] = new JsonObject { ["object"] = obj },
            }.ToJsonString();

            JsonObject Intent(string status, long received, string? error = null) => new()
            {
                ["id"] = pi, ["object"] = "payment_intent", ["amount"] = amount, ["amount_received"] = received,
                ["currency"] = "eur", ["status"] = status,
                ["metadata"] = new JsonObject { ["order_id"] = orderId.ToString() },
                ["last_payment_error"] = error is null ? null : new JsonObject { ["message"] = error },
            };

            JsonObject Charge(long refunded) => new()
            {
                ["id"] = $"ch_{runId}_{i}", ["object"] = "charge", ["amount"] = amount, ["amount_refunded"] = refunded,
                ["currency"] = "eur", ["payment_intent"] = pi, ["refunded"] = refunded == amount,
            };

            var roll = rng.NextDouble();
            if (roll < 0.10)
            {
                events.Add(Evt("payment_intent.payment_failed", Intent("requires_payment_method", 0, "Your card was declined.")));
                expected.Add(new(orderId, "PaymentFailed", 0, pi));
                continue;
            }

            if (roll < 0.30) events.Add(Evt("payment_intent.payment_failed", Intent("requires_payment_method", 0, "Insufficient funds.")));
            events.Add(Evt("payment_intent.succeeded", Intent("succeeded", amount)));

            var refund = rng.NextDouble();
            if (refund < 0.15)
            {
                events.Add(Evt("charge.refunded", Charge(amount)));
                expected.Add(new(orderId, "Refunded", amount, pi));
            }
            else if (refund < 0.30)
            {
                var first = amount / 4;
                var second = amount / 2;
                events.Add(Evt("charge.refunded", Charge(first)));
                events.Add(Evt("charge.refunded", Charge(second)));
                expected.Add(new(orderId, "PartiallyRefunded", second, pi));
            }
            else
            {
                expected.Add(new(orderId, "Paid", 0, pi));
            }
        }

        var deliveries = new List<string>(events);
        foreach (var e in events)
        {
            if (rng.NextDouble() < o.Duplicates) deliveries.Add(e);
        }
        if (o.Shuffle) rng.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(deliveries));
        progress?.Invoke($"{o.Orders} orders, {events.Count} events, {deliveries.Count} deliveries ({deliveries.Count - events.Count} duplicates)");

        var send = Stopwatch.StartNew();
        var accepted = 0;
        var rejected = 0;
        var ackMs = new double[deliveries.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, deliveries.Count), new ParallelOptions { MaxDegreeOfParallelism = o.Concurrency, CancellationToken = ct }, async (i, token) =>
        {
            var body = deliveries[i];
            var started = Stopwatch.GetTimestamp();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("Stripe-Signature", WebhookSignature.CreateHeader(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), body));
            using var response = await http.SendAsync(request, token);
            ackMs[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (response.IsSuccessStatusCode) Interlocked.Increment(ref accepted); else Interlocked.Increment(ref rejected);
        });
        send.Stop();
        progress?.Invoke($"Delivered in {send.Elapsed.TotalSeconds:F1}s ({deliveries.Count / send.Elapsed.TotalSeconds:F0}/s): {accepted} accepted, {rejected} rejected");

        var settle = Stopwatch.StartNew();
        var timeout = o.SettleTimeout ?? TimeSpan.FromSeconds(60);
        List<string> mismatches;
        while (true)
        {
            mismatches = [];
            foreach (var exp in expected)
            {
                var view = await http.GetFromJsonAsync<JsonElement>($"/orders/{exp.Id}", ct);
                var status = view.GetProperty("status").GetString();
                var refunded = view.GetProperty("refundedMinor").GetInt64();
                var pi = view.GetProperty("paymentIntentId").GetString();
                if (status != exp.Status || refunded != exp.RefundedMinor || pi != exp.PaymentIntentId)
                    mismatches.Add($"{exp.Id}: {status}/{refunded}, expected {exp.Status}/{exp.RefundedMinor}");
            }
            if (mismatches.Count == 0 || settle.Elapsed > timeout) break;
            await Task.Delay(500, ct);
        }
        settle.Stop();

        return new ChaosReport(o.Orders, events.Count, deliveries.Count, deliveries.Count - events.Count, accepted, rejected,
            o.Orders - mismatches.Count, mismatches, send.Elapsed, settle.Elapsed, ackMs);
    }
}
