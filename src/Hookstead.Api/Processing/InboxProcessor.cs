using System.Text.Json;
using Hookstead.Api.Data;
using Hookstead.Api.Domain;
using Hookstead.Api.Stripe;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hookstead.Api.Processing;

/// <summary>
/// Takes pending inbox events one at a time. Several instances can run against the same database: rows are claimed
/// with FOR UPDATE SKIP LOCKED, and the order change, the inbox status and the outbox message commit together.
/// </summary>
public sealed class InboxProcessor(IServiceScopeFactory scopes, IOptions<HooksteadOptions> options, TimeProvider clock, ILogger<InboxProcessor> log)
    : BackgroundService
{
    private ProcessingOptions Opts => options.Value.Processing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Opts.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            bool worked;
            try { worked = await ProcessNextAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Inbox loop failed; retrying");
                worked = false;
            }
            if (!worked) await Task.Delay(Opts.IdleDelay, clock, stoppingToken);
        }
    }

    /// <summary>Processes one due event. Returns false when nothing was due.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        string? claimedId = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HooksteadDb>();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = clock.GetUtcNow();

            var evt = await db.InboxEvents
                .FromSql($"""
                    SELECT * FROM inbox_events
                    WHERE status = 'Pending' AND next_attempt_at <= {now}
                    ORDER BY stripe_created_at, received_at
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                    """)
                .SingleOrDefaultAsync(ct);
            if (evt is null) return false;
            claimedId = evt.Id;

            evt.Attempts++;
            if (!StripeEvent.TryParse(evt.Payload, out var stripe))
            {
                Finish(evt, InboxStatus.DeadLettered, now, "Payload could not be parsed.");
            }
            else
            {
                var order = await FindOrderAsync(db, stripe!, ct);
                var outcome = PaymentStateMachine.Apply(order, stripe!, now);
                switch (outcome)
                {
                    case Outcome.Applied applied:
                        db.OutboxMessages.Add(Notification(applied.Notification, order!, stripe!, now));
                        Finish(evt, InboxStatus.Processed, now, null);
                        break;
                    case Outcome.Ignored ignored:
                        Finish(evt, InboxStatus.Ignored, now, ignored.Reason);
                        break;
                    case Outcome.RetryLater retry:
                        Reschedule(evt, now, retry.Reason);
                        break;
                    case Outcome.Rejected rejected:
                        Finish(evt, InboxStatus.DeadLettered, now, rejected.Reason);
                        log.LogWarning("Event {EventId} dead-lettered: {Reason}", evt.Id, rejected.Reason);
                        break;
                }
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (Exception ex) when (claimedId is not null && ex is not OperationCanceledException)
        {
            // The transaction rolled back, including the attempt counter: record the failure separately.
            if (ex is DbUpdateConcurrencyException) log.LogInformation("Order changed while processing {EventId}; will retry", claimedId);
            else log.LogError(ex, "Processing {EventId} failed", claimedId);
            await RecordFailureAsync(claimedId, ex, ct);
            return true;
        }
    }

    /// <summary>Loads the order with a row lock, so two workers handling events of the same order take turns.</summary>
    private static async Task<Order?> FindOrderAsync(HooksteadDb db, StripeEvent evt, CancellationToken ct)
    {
        if (evt.Type.StartsWith("payment_intent.", StringComparison.Ordinal))
        {
            return Guid.TryParse(evt.Str("metadata", "order_id"), out var orderId)
                ? await db.Orders.FromSql($"SELECT *, xmin FROM orders WHERE id = {orderId} FOR UPDATE").SingleOrDefaultAsync(ct)
                : null;
        }

        var pi = evt.Str("payment_intent");
        return pi is null
            ? null
            : await db.Orders.FromSql($"SELECT *, xmin FROM orders WHERE payment_intent_id = {pi} FOR UPDATE").SingleOrDefaultAsync(ct);
    }

    private static void Finish(InboxEvent evt, InboxStatus status, DateTimeOffset now, string? note)
    {
        evt.Status = status;
        evt.ProcessedAt = now;
        evt.LastError = note;
    }

    private void Reschedule(InboxEvent evt, DateTimeOffset now, string reason)
    {
        if (evt.Attempts >= Opts.MaxAttempts)
        {
            Finish(evt, InboxStatus.DeadLettered, now, $"Gave up after {evt.Attempts} attempts: {reason}");
            log.LogWarning("Event {EventId} dead-lettered after {Attempts} attempts", evt.Id, evt.Attempts);
            return;
        }
        evt.LastError = reason;
        evt.NextAttemptAt = now + Backoff.Next(evt.Attempts, Opts.BaseRetryDelay, Opts.MaxRetryDelay);
    }

    private async Task RecordFailureAsync(string id, Exception ex, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HooksteadDb>();
        var evt = await db.InboxEvents.FindAsync([id], ct);
        if (evt is null) return;
        evt.Attempts++;
        var message = $"{ex.GetType().Name}: {ex.Message}";
        Reschedule(evt, clock.GetUtcNow(), message.Length > 1900 ? message[..1900] : message);
        await db.SaveChangesAsync(ct);
    }

    private static OutboxMessage Notification(string type, Order order, StripeEvent evt, DateTimeOffset now)
    {
        var id = Guid.CreateVersion7(now);
        var payload = JsonSerializer.Serialize(new
        {
            id,
            type,
            orderId = order.Id,
            status = order.Status.ToString(),
            amountMinor = order.AmountMinor,
            refundedMinor = order.RefundedMinor,
            currency = order.Currency,
            stripeEventId = evt.Id,
            occurredAt = evt.Created,
        }, JsonSerializerOptions.Web);
        return new OutboxMessage { MessageId = id, Type = type, Payload = payload, CreatedAt = now, NextAttemptAt = now };
    }
}
