namespace Hookstead.Api;

public sealed class HooksteadOptions
{
    public const string Section = "Hookstead";

    /// <summary>Stripe endpoint secrets (whsec_...). Several are allowed while rotating.</summary>
    public List<string> StripeWebhookSecrets { get; set; } = [];

    public TimeSpan SignatureTolerance { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Required in the X-Admin-Key header for /admin endpoints. Admin endpoints are off when empty.</summary>
    public string? AdminApiKey { get; set; }

    public ProcessingOptions Processing { get; set; } = new();

    public NotificationOptions Notifications { get; set; } = new();
}

public sealed class ProcessingOptions
{
    public TimeSpan IdleDelay { get; set; } = TimeSpan.FromSeconds(1);
    public int MaxAttempts { get; set; } = 8;
    public TimeSpan BaseRetryDelay { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(30);
    public bool Enabled { get; set; } = true;
}

public sealed class NotificationOptions
{
    /// <summary>Where order notifications are POSTed. Nothing is sent when empty.</summary>
    public string? Url { get; set; }
    public string? Secret { get; set; }
    public int MaxAttempts { get; set; } = 10;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}
