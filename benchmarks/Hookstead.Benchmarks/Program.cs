using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Hookstead.Api.Data;
using Hookstead.Api.Domain;
using Hookstead.Api.Signatures;
using Hookstead.Api.Stripe;

BenchmarkSwitcher.FromAssembly(typeof(WebhookHotPath).Assembly).Run(args);

/// <summary>
/// The CPU work done for every webhook before and after the database: signature check, JSON parse, state machine.
/// The database round trips dominate the real cost; see the load test in docs/BENCHMARKS.md for end-to-end numbers.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public class WebhookHotPath
{
    private const string Secret = "whsec_benchmark_secret_0123456789";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private string _body = "";
    private string _header = "";
    private string[] _secrets = [];
    private StripeEvent _event = null!;

    [GlobalSetup]
    public void Setup()
    {
        _body = SamplePayload.PaymentIntentSucceeded();
        _header = WebhookSignature.CreateHeader(Secret, Now.ToUnixTimeSeconds(), _body);
        _secrets = [Secret];
        StripeEvent.TryParse(_body, out var evt);
        _event = evt!;
    }

    [Benchmark(Description = "Verify Stripe-Signature (2.8 KB body)")]
    public SignatureResult Verify() => WebhookSignature.Verify(_header, _body, _secrets, Now, TimeSpan.FromMinutes(5));

    [Benchmark(Description = "Verify, two secrets (rotation, 2nd matches)")]
    public SignatureResult VerifyDuringRotation() =>
        WebhookSignature.Verify(_header, _body, ["whsec_old_secret_abcdefghijklmnop", Secret], Now, TimeSpan.FromMinutes(5));

    [Benchmark(Description = "Parse event JSON")]
    public bool Parse() => StripeEvent.TryParse(_body, out _);

    [Benchmark(Description = "Apply payment_intent.succeeded")]
    public Outcome Apply()
    {
        var order = new Order { Id = Guid.Empty, AmountMinor = 2000, Currency = "usd" };
        return PaymentStateMachine.Apply(order, _event, Now);
    }
}

internal static class SamplePayload
{
    /// <summary>Shaped like a real Stripe test-mode payment_intent.succeeded event (values are made up).</summary>
    public static string PaymentIntentSucceeded() => """
        {
          "id": "evt_3QbenchA1b2C3d4E5f6G7h8",
          "object": "event",
          "api_version": "2024-06-20",
          "created": 1800000000,
          "data": {
            "object": {
              "id": "pi_3QbenchA1b2C3d4E5f6G7h8",
              "object": "payment_intent",
              "amount": 2000,
              "amount_capturable": 0,
              "amount_details": { "tip": {} },
              "amount_received": 2000,
              "application": null,
              "application_fee_amount": null,
              "automatic_payment_methods": { "allow_redirects": "always", "enabled": true },
              "canceled_at": null,
              "cancellation_reason": null,
              "capture_method": "automatic_async",
              "client_secret": "pi_3QbenchA1b2C3d4E5f6G7h8_secret_redacted",
              "confirmation_method": "automatic",
              "created": 1799999990,
              "currency": "usd",
              "customer": null,
              "description": "(created by Stripe CLI)",
              "invoice": null,
              "last_payment_error": null,
              "latest_charge": "ch_3QbenchA1b2C3d4E5f6G7h8",
              "livemode": false,
              "metadata": { "order_id": "00000000-0000-0000-0000-000000000000" },
              "next_action": null,
              "on_behalf_of": null,
              "payment_method": "pm_1QbenchA1b2C3d4E5f6G7h8",
              "payment_method_configuration_details": { "id": "pmc_1QbenchA1b2C3d4E5f6G7h8", "parent": null },
              "payment_method_options": {
                "card": { "installments": null, "mandate_options": null, "network": null, "request_three_d_secure": "automatic" },
                "link": { "persistent_token": null }
              },
              "payment_method_types": [ "card", "link" ],
              "processing": null,
              "receipt_email": null,
              "review": null,
              "setup_future_usage": null,
              "shipping": {
                "address": { "city": "San Francisco", "country": "US", "line1": "510 Townsend St", "line2": null, "postal_code": "94103", "state": "CA" },
                "carrier": null, "name": "Jenny Rosen", "phone": null, "tracking_number": null
              },
              "source": null,
              "statement_descriptor": null,
              "statement_descriptor_suffix": null,
              "status": "succeeded",
              "transfer_data": null,
              "transfer_group": null
            }
          },
          "livemode": false,
          "pending_webhooks": 2,
          "request": { "id": "req_benchA1b2C3d4E5", "idempotency_key": "c0ffee00-1111-2222-3333-444455556666" },
          "type": "payment_intent.succeeded"
        }
        """;
}
