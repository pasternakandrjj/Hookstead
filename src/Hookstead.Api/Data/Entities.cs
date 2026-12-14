namespace Hookstead.Api.Data;

public enum OrderStatus { Pending, Paid, PaymentFailed, PartiallyRefunded, Refunded }

public sealed class Order
{
    public Guid Id { get; set; }
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = "eur";
    public OrderStatus Status { get; set; }
    public string? PaymentIntentId { get; set; }
    public long RefundedMinor { get; set; }
    public string? FailureReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public enum InboxStatus { Pending, Processed, Ignored, DeadLettered }

/// <summary>Every Stripe event exactly once, keyed by Stripe's event id. Duplicates are dropped on insert.</summary>
public sealed class InboxEvent
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public DateTimeOffset StripeCreatedAt { get; set; }
    public string Payload { get; set; } = "";
    public InboxStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>Notifications written in the same transaction as the order change, sent later with retries.</summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }
    public Guid MessageId { get; set; }
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public bool DeadLettered { get; set; }
    public string? LastError { get; set; }
}
