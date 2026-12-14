using Hookstead.Api.Data;
using Hookstead.Api.Stripe;

namespace Hookstead.Api.Domain;

public abstract record Outcome
{
    /// <summary>The order changed; send this notification.</summary>
    public sealed record Applied(string Notification) : Outcome;
    /// <summary>Nothing to do (duplicate or stale event).</summary>
    public sealed record Ignored(string Reason) : Outcome;
    /// <summary>The event came too early (out of order); try again later.</summary>
    public sealed record RetryLater(string Reason) : Outcome;
    /// <summary>The event can never apply and needs a human (dead letter).</summary>
    public sealed record Rejected(string Reason) : Outcome;
}

/// <summary>
/// Applies a Stripe event to an order. Stripe does not guarantee order or uniqueness of deliveries, so every
/// transition is safe to repeat and events that arrive too early are retried instead of lost.
/// </summary>
public static class PaymentStateMachine
{
    public static readonly string[] HandledTypes = ["payment_intent.succeeded", "payment_intent.payment_failed", "charge.refunded"];

    public static Outcome Apply(Order? order, StripeEvent evt, DateTimeOffset now) => evt.Type switch
    {
        "payment_intent.succeeded" => Succeeded(order, evt, now),
        "payment_intent.payment_failed" => Failed(order, evt, now),
        "charge.refunded" => Refunded(order, evt, now),
        _ => new Outcome.Ignored($"Event type {evt.Type} is not handled."),
    };

    private static Outcome Succeeded(Order? order, StripeEvent evt, DateTimeOffset now)
    {
        if (order is null) return new Outcome.Rejected("No order matches metadata.order_id.");
        var pi = evt.Str("id");

        if (order.Status is OrderStatus.Paid or OrderStatus.PartiallyRefunded or OrderStatus.Refunded)
        {
            return order.PaymentIntentId == pi
                ? new Outcome.Ignored("Order is already paid by this payment intent.")
                : new Outcome.Rejected($"Order is already paid by {order.PaymentIntentId}; {pi} would be a double charge.");
        }

        var received = evt.Long("amount_received");
        var currency = evt.Str("currency");
        if (received != order.AmountMinor || !string.Equals(currency, order.Currency, StringComparison.OrdinalIgnoreCase))
            return new Outcome.Rejected($"Amount mismatch: received {received} {currency}, order is {order.AmountMinor} {order.Currency}.");

        order.Status = OrderStatus.Paid;
        order.PaymentIntentId = pi;
        order.PaidAt = evt.Created;
        order.FailureReason = null;
        order.UpdatedAt = now;
        return new Outcome.Applied("order.paid");
    }

    private static Outcome Failed(Order? order, StripeEvent evt, DateTimeOffset now)
    {
        if (order is null) return new Outcome.Rejected("No order matches metadata.order_id.");
        if (order.Status != OrderStatus.Pending)
            return new Outcome.Ignored($"Order is {order.Status}; a failed attempt no longer changes it.");

        order.Status = OrderStatus.PaymentFailed;
        order.PaymentIntentId = evt.Str("id");
        order.FailureReason = evt.Str("last_payment_error", "message") ?? "Payment failed.";
        order.UpdatedAt = now;
        return new Outcome.Applied("order.payment_failed");
    }

    private static Outcome Refunded(Order? order, StripeEvent evt, DateTimeOffset now)
    {
        if (order is null || order.Status is OrderStatus.Pending or OrderStatus.PaymentFailed)
            return new Outcome.RetryLater("Refund arrived before the payment was recorded.");

        // amount_refunded is cumulative, so a late or repeated event never lowers the total.
        var refunded = evt.Long("amount_refunded") ?? 0;
        if (refunded <= order.RefundedMinor) return new Outcome.Ignored("Refund already recorded.");
        if (refunded > order.AmountMinor) return new Outcome.Rejected($"Refund {refunded} is larger than the order amount {order.AmountMinor}.");

        order.RefundedMinor = refunded;
        order.Status = refunded == order.AmountMinor ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded;
        order.UpdatedAt = now;
        return new Outcome.Applied("order.refunded");
    }
}
