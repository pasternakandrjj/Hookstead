using System.Text;
using Hookstead.Api.Data;
using Hookstead.Api.Signatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hookstead.Api.Processing;

/// <summary>
/// Sends outbox messages as signed webhooks (same t=,v1= scheme as Stripe), at least once, with backoff.
/// Receivers must deduplicate by the Webhook-Id header.
/// </summary>
public sealed class OutboxDispatcher(
    IServiceScopeFactory scopes, IHttpClientFactory http, IOptions<HooksteadOptions> options, TimeProvider clock, ILogger<OutboxDispatcher> log)
    : BackgroundService
{
    public const string HttpClientName = "notifications";

    private NotificationOptions Opts => options.Value.Notifications;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Processing.Enabled || string.IsNullOrWhiteSpace(Opts.Url)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            bool worked;
            try { worked = await SendNextAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Outbox loop failed; retrying");
                worked = false;
            }
            if (!worked) await Task.Delay(options.Value.Processing.IdleDelay, clock, stoppingToken);
        }
    }

    public async Task<bool> SendNextAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HooksteadDb>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();

        // The row stays locked while the request runs (bounded by the HTTP timeout), so no other instance sends it.
        var msg = await db.OutboxMessages
            .FromSql($"""
                SELECT * FROM outbox_messages
                WHERE sent_at IS NULL AND NOT dead_lettered AND next_attempt_at <= {now}
                ORDER BY id
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """)
            .SingleOrDefaultAsync(ct);
        if (msg is null) return false;

        msg.Attempts++;
        string? error = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Opts.Url) { Content = new StringContent(msg.Payload, Encoding.UTF8, "application/json") };
            request.Headers.Add("Webhook-Id", msg.MessageId.ToString());
            if (!string.IsNullOrEmpty(Opts.Secret))
                request.Headers.Add("Hookstead-Signature", WebhookSignature.CreateHeader(Opts.Secret, now.ToUnixTimeSeconds(), msg.Payload));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Opts.Timeout);
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) error = $"HTTP {(int)response.StatusCode}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
        }

        if (error is null)
        {
            msg.SentAt = now;
            msg.LastError = null;
        }
        else if (msg.Attempts >= Opts.MaxAttempts)
        {
            msg.DeadLettered = true;
            msg.LastError = error;
            log.LogWarning("Notification {MessageId} dead-lettered after {Attempts} attempts: {Error}", msg.MessageId, msg.Attempts, error);
        }
        else
        {
            msg.LastError = error;
            msg.NextAttemptAt = now + Backoff.Next(msg.Attempts, options.Value.Processing.BaseRetryDelay, options.Value.Processing.MaxRetryDelay);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
