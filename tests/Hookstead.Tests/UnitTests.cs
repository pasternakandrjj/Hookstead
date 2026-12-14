using System.Text.Json.Nodes;
using Hookstead.Api.Data;
using Hookstead.Api.Domain;
using Hookstead.Api.Processing;
using Hookstead.Api.Signatures;
using Hookstead.Api.Stripe;

namespace Hookstead.Tests;

public class SignatureTests
{
    private const string Secret = "whsec_test_secret_1234567890";
    private const string Body = """{"id":"evt_1","type":"payment_intent.succeeded"}""";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    [Fact]
    public void Matches_the_documented_scheme()
    {
        // HMAC-SHA256("whsec_test_secret_1234567890", "1800000000.{body}") computed independently with Python's hmac module.
        Assert.Equal("5688765d560d1c4ab0bb12a1ac3d676549cca6d6a35f04bcd2bd8da3c27b9e79", WebhookSignature.Compute(Secret, 1_800_000_000, Body));
    }

    [Fact]
    public void Valid_header_passes() =>
        Assert.Equal(SignatureResult.Valid, WebhookSignature.Verify(WebhookSignature.CreateHeader(Secret, Now.ToUnixTimeSeconds(), Body), Body, [Secret], Now, Tolerance));

    [Fact]
    public void Tampered_body_wrong_secret_and_old_timestamp_fail()
    {
        var header = WebhookSignature.CreateHeader(Secret, Now.ToUnixTimeSeconds(), Body);
        Assert.Equal(SignatureResult.Mismatch, WebhookSignature.Verify(header, Body.Replace("evt_1", "evt_2"), [Secret], Now, Tolerance));
        Assert.Equal(SignatureResult.Mismatch, WebhookSignature.Verify(header, Body, ["whsec_other_secret_000000"], Now, Tolerance));
        Assert.Equal(SignatureResult.Expired, WebhookSignature.Verify(header, Body, [Secret], Now.AddMinutes(6), Tolerance));
    }

    [Fact]
    public void Rotating_secrets_and_extra_signatures_are_supported()
    {
        var t = Now.ToUnixTimeSeconds();
        var header = $"t={t},v1={new string('0', 64)},v1={WebhookSignature.Compute("whsec_new_secret_0000000", t, Body)},v0=legacy";
        Assert.Equal(SignatureResult.Valid, WebhookSignature.Verify(header, Body, [Secret, "whsec_new_secret_0000000"], Now, Tolerance));
    }

    [Theory]
    [InlineData(null, SignatureResult.MissingHeader)]
    [InlineData("", SignatureResult.MissingHeader)]
    [InlineData("garbage", SignatureResult.Malformed)]
    [InlineData("t=abc,v1=00", SignatureResult.Malformed)]
    [InlineData("t=1800000000", SignatureResult.Malformed)]
    public void Broken_headers_are_rejected(string? header, SignatureResult expected) =>
        Assert.Equal(expected, WebhookSignature.Verify(header, Body, [Secret], Now, Tolerance));
}

public class StateMachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static Order NewOrder(long amount = 2000) => new() { Id = Guid.NewGuid(), AmountMinor = amount, Currency = "eur" };

    private static StripeEvent Evt(string type, JsonObject obj)
    {
        Assert.True(StripeEvent.TryParse(new JsonObject { ["id"] = "evt_x", ["type"] = type, ["created"] = 1_800_000_000, ["data"] = new JsonObject { ["object"] = obj } }.ToJsonString(), out var e));
        return e!;
    }

    private static StripeEvent Succeeded(string pi = "pi_1", long received = 2000, string currency = "eur") =>
        Evt("payment_intent.succeeded", new JsonObject { ["id"] = pi, ["amount_received"] = received, ["currency"] = currency });

    private static StripeEvent FailedEvt() =>
        Evt("payment_intent.payment_failed", new JsonObject { ["id"] = "pi_1", ["last_payment_error"] = new JsonObject { ["message"] = "Card declined." } });

    private static StripeEvent RefundEvt(long refunded) =>
        Evt("charge.refunded", new JsonObject { ["payment_intent"] = "pi_1", ["amount_refunded"] = refunded });

    [Fact]
    public void Success_marks_paid_once()
    {
        var order = NewOrder();
        Assert.Equal(new Outcome.Applied("order.paid"), PaymentStateMachine.Apply(order, Succeeded(), Now));
        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Equal("pi_1", order.PaymentIntentId);
        Assert.IsType<Outcome.Ignored>(PaymentStateMachine.Apply(order, Succeeded(), Now));
    }

    [Fact]
    public void A_second_payment_intent_for_a_paid_order_is_a_double_charge()
    {
        var order = NewOrder();
        PaymentStateMachine.Apply(order, Succeeded(), Now);
        var outcome = Assert.IsType<Outcome.Rejected>(PaymentStateMachine.Apply(order, Succeeded("pi_2"), Now));
        Assert.Contains("double charge", outcome.Reason);
    }

    [Theory]
    [InlineData(1999, "eur")]
    [InlineData(2000, "usd")]
    public void Amount_or_currency_mismatch_is_rejected(long received, string currency) =>
        Assert.IsType<Outcome.Rejected>(PaymentStateMachine.Apply(NewOrder(), Succeeded(received: received, currency: currency), Now));

    [Fact]
    public void Late_failure_does_not_undo_a_payment_but_early_failure_is_recorded()
    {
        var paid = NewOrder();
        PaymentStateMachine.Apply(paid, Succeeded(), Now);
        Assert.IsType<Outcome.Ignored>(PaymentStateMachine.Apply(paid, FailedEvt(), Now));
        Assert.Equal(OrderStatus.Paid, paid.Status);

        var retried = NewOrder();
        Assert.IsType<Outcome.Applied>(PaymentStateMachine.Apply(retried, FailedEvt(), Now));
        Assert.Equal("Card declined.", retried.FailureReason);
        Assert.IsType<Outcome.Applied>(PaymentStateMachine.Apply(retried, Succeeded(), Now));
        Assert.Equal(OrderStatus.Paid, retried.Status);
        Assert.Null(retried.FailureReason);
    }

    [Fact]
    public void Refunds_are_cumulative_and_never_go_backwards()
    {
        var order = NewOrder();
        Assert.IsType<Outcome.RetryLater>(PaymentStateMachine.Apply(order, RefundEvt(500), Now));
        PaymentStateMachine.Apply(order, Succeeded(), Now);

        Assert.IsType<Outcome.Applied>(PaymentStateMachine.Apply(order, RefundEvt(1000), Now));
        Assert.Equal((OrderStatus.PartiallyRefunded, 1000L), (order.Status, order.RefundedMinor));
        Assert.IsType<Outcome.Ignored>(PaymentStateMachine.Apply(order, RefundEvt(500), Now));
        Assert.Equal(1000, order.RefundedMinor);
        Assert.IsType<Outcome.Applied>(PaymentStateMachine.Apply(order, RefundEvt(2000), Now));
        Assert.Equal(OrderStatus.Refunded, order.Status);
        Assert.IsType<Outcome.Rejected>(PaymentStateMachine.Apply(order, RefundEvt(2500), Now));
    }

    [Fact]
    public void Unknown_types_are_ignored() =>
        Assert.IsType<Outcome.Ignored>(PaymentStateMachine.Apply(NewOrder(), Evt("customer.created", []), Now));

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"id":"evt_1"}""")]
    [InlineData("""{"id":"evt_1","type":"x","created":"yesterday","data":{"object":{}}}""")]
    [InlineData("[]")]
    public void Garbage_is_not_an_event(string json) => Assert.False(StripeEvent.TryParse(json, out _));
}

public class BackoffTests
{
    [Theory]
    [InlineData(1, 500, 1000)]
    [InlineData(3, 2000, 4000)]
    [InlineData(30, 30000, 60000)]
    public void Grows_exponentially_with_jitter_and_a_cap(int attempt, double minMs, double maxMs)
    {
        for (var seed = 0; seed < 50; seed++)
        {
            var d = Backoff.Next(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), new Random(seed)).TotalMilliseconds;
            Assert.InRange(d, minMs, maxMs);
        }
    }
}
