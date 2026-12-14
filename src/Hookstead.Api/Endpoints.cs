using System.Text;
using Hookstead.Api.Data;
using Hookstead.Api.Signatures;
using Hookstead.Api.Stripe;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hookstead.Api;

public sealed record CreateOrder(long AmountMinor, string Currency);

public sealed record OrderView(Guid Id, long AmountMinor, string Currency, string Status, long RefundedMinor, string? PaymentIntentId, string? FailureReason, DateTimeOffset? PaidAt)
{
    public static OrderView From(Order o) => new(o.Id, o.AmountMinor, o.Currency, o.Status.ToString(), o.RefundedMinor, o.PaymentIntentId, o.FailureReason, o.PaidAt);
}

public static class Endpoints
{
    public const int MaxBodyBytes = 256 * 1024;

    public static void Map(WebApplication app)
    {
        app.MapPost("/webhooks/stripe", ReceiveStripe);

        app.MapPost("/orders", async Task<Results<Created<OrderView>, ValidationProblem>> (CreateOrder body, HooksteadDb db, TimeProvider clock, CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (body.AmountMinor is <= 0 or > 100_000_000) errors["amountMinor"] = ["Must be between 1 and 100000000."];
            if (body.Currency is not { Length: 3 } || !body.Currency.All(char.IsAsciiLetter)) errors["currency"] = ["Must be a 3-letter ISO code."];
            if (errors.Count > 0) return TypedResults.ValidationProblem(errors);

            var now = clock.GetUtcNow();
            var order = new Order { Id = Guid.CreateVersion7(now), AmountMinor = body.AmountMinor, Currency = body.Currency.ToLowerInvariant(), CreatedAt = now, UpdatedAt = now };
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            return TypedResults.Created($"/orders/{order.Id}", OrderView.From(order));
        });

        app.MapGet("/orders/{id:guid}", async Task<Results<Ok<OrderView>, NotFound>> (Guid id, HooksteadDb db, CancellationToken ct) =>
            await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct) is { } o ? TypedResults.Ok(OrderView.From(o)) : TypedResults.NotFound());

        var admin = app.MapGroup("/admin").AddEndpointFilter(async (ctx, next) =>
        {
            var key = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<HooksteadOptions>>().Value.AdminApiKey;
            var given = ctx.HttpContext.Request.Headers["X-Admin-Key"].ToString();
            if (string.IsNullOrEmpty(key) || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(key)))
                return Results.Unauthorized();
            return await next(ctx);
        });

        admin.MapGet("/inbox", async (string? status, HooksteadDb db, CancellationToken ct) =>
        {
            var q = db.InboxEvents.AsNoTracking();
            if (Enum.TryParse<InboxStatus>(status, true, out var s)) q = q.Where(e => e.Status == s);
            return await q.OrderByDescending(e => e.ReceivedAt).Take(100)
                .Select(e => new { e.Id, e.Type, Status = e.Status.ToString(), e.Attempts, e.LastError, e.ReceivedAt, e.NextAttemptAt })
                .ToListAsync(ct);
        });

        admin.MapPost("/inbox/{id}/replay", async Task<Results<Accepted, NotFound>> (string id, HooksteadDb db, TimeProvider clock, CancellationToken ct) =>
        {
            var evt = await db.InboxEvents.FindAsync([id], ct);
            if (evt is null) return TypedResults.NotFound();
            evt.Status = InboxStatus.Pending;
            evt.Attempts = 0;
            evt.NextAttemptAt = clock.GetUtcNow();
            evt.ProcessedAt = null;
            await db.SaveChangesAsync(ct);
            return TypedResults.Accepted($"/admin/inbox?status=pending");
        });

        admin.MapGet("/stats", async (HooksteadDb db, CancellationToken ct) => new
        {
            inbox = await db.InboxEvents.GroupBy(e => e.Status).Select(g => new { Status = g.Key.ToString(), Count = g.Count() }).ToListAsync(ct),
            orders = await db.Orders.GroupBy(o => o.Status).Select(g => new { Status = g.Key.ToString(), Count = g.Count() }).ToListAsync(ct),
            outboxPending = await db.OutboxMessages.CountAsync(m => m.SentAt == null && !m.DeadLettered, ct),
            outboxDeadLettered = await db.OutboxMessages.CountAsync(m => m.DeadLettered, ct),
        });
    }

    /// <summary>Verify, store once, answer fast. Processing happens in the background.</summary>
    private static async Task<IResult> ReceiveStripe(HttpRequest request, HooksteadDb db, IOptions<HooksteadOptions> options, TimeProvider clock, ILogger<HooksteadDb> log, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        string body;
        using (var reader = new StreamReader(request.Body, Encoding.UTF8))
        {
            var buffer = new char[MaxBodyBytes + 1];
            var read = await reader.ReadBlockAsync(buffer, ct);
            if (read > MaxBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            body = new string(buffer, 0, read);
        }

        var now = clock.GetUtcNow();
        var o = options.Value;
        var check = WebhookSignature.Verify(request.Headers["Stripe-Signature"], body, o.StripeWebhookSecrets, now, o.SignatureTolerance);
        if (check != SignatureResult.Valid)
        {
            log.LogWarning("Rejected Stripe webhook: {Reason}", check);
            return Results.Problem($"Signature check failed: {check}.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (!StripeEvent.TryParse(body, out var evt))
            return Results.Problem("Not a Stripe event.", statusCode: StatusCodes.Status400BadRequest);

        // ON CONFLICT makes duplicate deliveries (Stripe retries, replays) a no-op, even when two arrive at the same moment.
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO inbox_events (id, type, stripe_created_at, payload, status, attempts, received_at, next_attempt_at)
            VALUES ({evt!.Id}, {evt.Type}, {evt.Created}, CAST({body} AS jsonb), 'Pending', 0, {now}, {now})
            ON CONFLICT (id) DO NOTHING
            """, ct);

        return Results.Ok(new { received = evt.Id, duplicate = inserted == 0 });
    }
}
