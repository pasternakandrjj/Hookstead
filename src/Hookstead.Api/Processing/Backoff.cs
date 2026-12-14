namespace Hookstead.Api.Processing;

public static class Backoff
{
    /// <summary>Exponential backoff with full jitter: random between half and the full capped delay.</summary>
    public static TimeSpan Next(int attempt, TimeSpan baseDelay, TimeSpan max, Random? random = null)
    {
        var exp = Math.Min(attempt - 1, 20);
        var capped = Math.Min(baseDelay.TotalMilliseconds * Math.Pow(2, exp), max.TotalMilliseconds);
        var r = (random ?? Random.Shared).NextDouble();
        return TimeSpan.FromMilliseconds(capped * (0.5 + r / 2));
    }
}
