using System.Globalization;

namespace Hookstead.Chaos;

internal static class ChaosCli
{
    public static async Task<int> Main(string[] args)
    {
        var args2 = args.ToList();
        string? Arg(string name) { var i = args2.IndexOf(name); return i >= 0 && i + 1 < args2.Count ? args2[i + 1] : null; }

        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine("""
                hookstead-chaos --url http://localhost:5080 [--orders 100] [--duplicates 0.3] [--no-shuffle] [--concurrency 8] [--seed 1] [--timeout 60]
                The signing secret is read from HOOKSTEAD_STRIPE_SECRET (never from arguments).
                """);
            return 0;
        }

        var secret = Environment.GetEnvironmentVariable("HOOKSTEAD_STRIPE_SECRET");
        if (string.IsNullOrEmpty(secret))
        {
            Console.Error.WriteLine("Set HOOKSTEAD_STRIPE_SECRET to the webhook secret the API is configured with.");
            return 2;
        }

        var inv = CultureInfo.InvariantCulture;
        var options = new ChaosOptions(
            Orders: int.Parse(Arg("--orders") ?? "100", inv),
            Duplicates: double.Parse(Arg("--duplicates") ?? "0.3", inv),
            Shuffle: !args.Contains("--no-shuffle"),
            Concurrency: int.Parse(Arg("--concurrency") ?? "8", inv),
            Seed: int.Parse(Arg("--seed") ?? "1", inv),
            SettleTimeout: TimeSpan.FromSeconds(int.Parse(Arg("--timeout") ?? "60", inv)));

        using var http = new HttpClient { BaseAddress = new Uri(Arg("--url") ?? "http://localhost:5080") };
        var report = await new ChaosRun(http, secret).RunAsync(options, Console.WriteLine);

        Console.WriteLine();
        Console.WriteLine($"Webhook answers: {report.DeliveriesPerSecond:F0}/s, p50 {report.AckPercentile(50):F1} ms, p95 {report.AckPercentile(95):F1} ms, p99 {report.AckPercentile(99):F1} ms");
        Console.WriteLine($"Orders correct: {report.Correct}/{report.Orders} (settled in {report.SettleTime.TotalSeconds:F1}s)");
        foreach (var m in report.Mismatches.Take(20)) Console.WriteLine("  " + m);
        Console.WriteLine(report.Passed ? "PASS" : "FAIL");
        return report.Passed ? 0 : 1;
    }
}
