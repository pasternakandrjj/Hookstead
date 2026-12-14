using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hookstead.Api.Data;
using Hookstead.Api.Signatures;
using Hookstead.Chaos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hookstead.Tests;

[Collection("postgres")]
public class IntegrationTests(PostgresFixture pg)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Guid> CreateOrder(HttpClient http, long amount = 2000)
    {
        var r = await http.PostAsJsonAsync("/orders", new { amountMinor = amount, currency = "EUR" }, Ct);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private static string Event(string id, string type, JsonObject obj, long created = 1_800_000_000) => new JsonObject
    {
        ["id"] = id, ["type"] = type, ["created"] = created, ["data"] = new JsonObject { ["object"] = obj },
    }.ToJsonString();

    private static string Succeeded(string id, Guid order, string pi = "pi_1", long amount = 2000) =>
        Event(id, "payment_intent.succeeded", new JsonObject
        {
            ["id"] = pi, ["amount_received"] = amount, ["currency"] = "eur", ["metadata"] = new JsonObject { ["order_id"] = order.ToString() },
        });

    private static string Refunded(string id, string pi, long refunded) =>
        Event(id, "charge.refunded", new JsonObject { ["payment_intent"] = pi, ["amount_refunded"] = refunded });

    private static async Task<HttpResponseMessage> Post(HttpClient http, string body, string? secret = ApiFactory.Secret, long? timestamp = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (secret is not null)
            req.Headers.Add("Stripe-Signature", WebhookSignature.CreateHeader(secret, timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), body));
        return await http.SendAsync(req, Ct);
    }

    private static async Task<JsonElement> WaitForOrder(HttpClient http, Guid id, Func<JsonElement, bool> done, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var o = await http.GetFromJsonAsync<JsonElement>($"/orders/{id}", Ct);
            if (done(o) || DateTime.UtcNow > until) return o;
            await Task.Delay(100, Ct);
        }
    }

    private static async Task<T> Db<T>(ApiFactory f, Func<HooksteadDb, Task<T>> query)
    {
        await using var scope = f.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<HooksteadDb>());
    }

    [Fact]
    public async Task Bad_signatures_and_payloads_are_rejected_before_storage()
    {
        await using var f = new ApiFactory(pg.NewDatabase());
        var http = f.CreateClient();
        var body = Succeeded("evt_sig", Guid.NewGuid());

        Assert.Equal(HttpStatusCode.BadRequest, (await Post(http, body, secret: null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(http, body, secret: "whsec_wrong_secret_123456")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(http, body, timestamp: DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(http, "{\"hello\":1}")).StatusCode);
        Assert.Equal(0, await Db(f, db => db.InboxEvents.CountAsync(Ct)));
    }

    [Fact]
    public async Task Duplicate_deliveries_store_one_event_and_send_one_notification()
    {
        var receiver = new FakeReceiver();
        await using var f = new ApiFactory(pg.NewDatabase(), receiver);
        var http = f.CreateClient();
        var order = await CreateOrder(http);
        var body = Succeeded("evt_dup", order);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Post(http, body)));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        var o = await WaitForOrder(http, order, x => x.GetProperty("status").GetString() == "Paid");
        Assert.Equal("Paid", o.GetProperty("status").GetString());
        await WaitUntil(() => !receiver.Received.IsEmpty);
        await Task.Delay(300, Ct);

        Assert.Equal(1, await Db(f, db => db.InboxEvents.CountAsync(Ct)));
        var sent = Assert.Single(receiver.Received);
        Assert.Equal("order.paid", JsonDocument.Parse(sent.Body).RootElement.GetProperty("type").GetString());
        Assert.Equal(SignatureResult.Valid, WebhookSignature.Verify(sent.Signature, sent.Body, [ApiFactory.NotifySecret], DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Refund_that_arrives_before_the_payment_is_retried_until_it_applies()
    {
        await using var f = new ApiFactory(pg.NewDatabase());
        var http = f.CreateClient();
        var order = await CreateOrder(http);

        Assert.Equal(HttpStatusCode.OK, (await Post(http, Refunded("evt_r1", "pi_1", 2000))).StatusCode);
        await Task.Delay(400, Ct);
        var early = await Db(f, db => db.InboxEvents.AsNoTracking().SingleAsync(e => e.Id == "evt_r1", Ct));
        Assert.Equal(InboxStatus.Pending, early.Status);
        Assert.Contains("before the payment", early.LastError);

        Assert.Equal(HttpStatusCode.OK, (await Post(http, Succeeded("evt_s1", order))).StatusCode);
        var o = await WaitForOrder(http, order, x => x.GetProperty("status").GetString() == "Refunded");
        Assert.Equal("Refunded", o.GetProperty("status").GetString());
        Assert.Equal(2000, o.GetProperty("refundedMinor").GetInt64());
    }

    [Fact]
    public async Task Amount_mismatch_is_dead_lettered_and_can_be_replayed_by_an_admin()
    {
        await using var f = new ApiFactory(pg.NewDatabase());
        var http = f.CreateClient();
        var order = await CreateOrder(http, amount: 5000);

        await Post(http, Succeeded("evt_bad", order, amount: 50));
        await WaitUntil(async () => await Db(f, db => db.InboxEvents.AnyAsync(e => e.Status == InboxStatus.DeadLettered, Ct)));

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/admin/inbox?status=deadlettered", Ct)).StatusCode);
        http.DefaultRequestHeaders.Add("X-Admin-Key", ApiFactory.AdminKey);
        var list = await http.GetFromJsonAsync<JsonElement>("/admin/inbox?status=deadlettered", Ct);
        Assert.Contains("Amount mismatch", list[0].GetProperty("lastError").GetString());
        Assert.Equal("Pending", (await http.GetFromJsonAsync<JsonElement>($"/orders/{order}", Ct)).GetProperty("status").GetString());

        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync("/admin/inbox/evt_bad/replay", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/admin/inbox/evt_missing/replay", null, Ct)).StatusCode);
    }

    [Fact]
    public async Task Notifications_are_retried_with_backoff_then_delivered()
    {
        var receiver = new FakeReceiver { FailFirst = 2 };
        await using var f = new ApiFactory(pg.NewDatabase(), receiver);
        var http = f.CreateClient();
        var order = await CreateOrder(http);
        await Post(http, Succeeded("evt_n1", order));

        await WaitUntil(() => !receiver.Received.IsEmpty);
        var msg = await Db(f, db => db.OutboxMessages.AsNoTracking().SingleAsync(Ct));
        Assert.Equal(3, msg.Attempts);
        Assert.NotNull(msg.SentAt);
        Assert.Equal(msg.MessageId.ToString(), receiver.Received.Single().Id);
    }

    [Fact]
    public async Task Chaos_two_instances_duplicates_and_random_order_end_consistent()
    {
        var receiver = new FakeReceiver();
        var cs = pg.NewDatabase();
        await using var a = new ApiFactory(cs, receiver);
        var http = a.CreateClient();
        await using var b = new ApiFactory(cs, receiver); // a second instance on the same database competes for work
        _ = b.CreateClient();

        var report = await new ChaosRun(http, ApiFactory.Secret).RunAsync(
            new ChaosOptions(Orders: 120, Duplicates: 0.4, Shuffle: true, Concurrency: 16, Seed: 7, SettleTimeout: TimeSpan.FromSeconds(60)), ct: Ct);

        Assert.True(report.Passed, string.Join("\n", report.Mismatches.Take(10)));
        Assert.True(report.Duplicates > 0);

        // Exactly one notification per applied change, even with two processors and duplicate deliveries.
        var perOrder = await Db(a, db => db.OutboxMessages.AsNoTracking().Select(m => m.Payload).ToListAsync(Ct));
        var paidTwice = perOrder.Select(p => JsonDocument.Parse(p).RootElement)
            .Where(p => p.GetProperty("type").GetString() == "order.paid")
            .GroupBy(p => p.GetProperty("orderId").GetGuid())
            .Count(g => g.Count() > 1);
        Assert.Equal(0, paidTwice);
        Assert.Equal(report.UniqueEvents, await Db(a, db => db.InboxEvents.CountAsync(Ct)));
    }

    private static async Task WaitUntil(Func<bool> condition, int seconds = 15) => await WaitUntil(() => Task.FromResult(condition()), seconds);

    private static async Task WaitUntil(Func<Task<bool>> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Condition not met in time.");
            await Task.Delay(100, Ct);
        }
    }
}
