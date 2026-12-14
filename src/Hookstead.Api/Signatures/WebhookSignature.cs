using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hookstead.Api.Signatures;

public enum SignatureResult { Valid, MissingHeader, Malformed, Expired, Mismatch }

/// <summary>
/// Stripe-style webhook signatures: header <c>t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256 of "t.body"&gt;</c>.
/// Used to verify incoming Stripe events and to sign Hookstead's own outgoing notifications.
/// </summary>
public static class WebhookSignature
{
    public static string Compute(string secret, long timestamp, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{body}"));
        return Convert.ToHexStringLower(mac);
    }

    public static string CreateHeader(string secret, long timestamp, string body) =>
        $"t={timestamp.ToString(CultureInfo.InvariantCulture)},v1={Compute(secret, timestamp, body)}";

    /// <summary>
    /// Checks the header against every given secret (so a secret can be rotated without downtime) and rejects
    /// timestamps outside the tolerance to stop replays of captured requests.
    /// </summary>
    public static SignatureResult Verify(string? header, string body, IReadOnlyCollection<string> secrets, DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrWhiteSpace(header)) return SignatureResult.MissingHeader;

        long? timestamp = null;
        var signatures = new List<byte[]>();
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) return SignatureResult.Malformed;
            var key = part[..eq];
            var value = part[(eq + 1)..];
            if (key == "t")
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var t)) return SignatureResult.Malformed;
                timestamp = t;
            }
            else if (key == "v1")
            {
                if (value.Length != 64) continue;
                try { signatures.Add(Convert.FromHexString(value)); }
                catch (FormatException) { return SignatureResult.Malformed; }
            }
            // Other schemes (v0 test signatures) are ignored, like Stripe's own libraries do.
        }

        if (timestamp is null || signatures.Count == 0) return SignatureResult.Malformed;
        if (Math.Abs(now.ToUnixTimeSeconds() - timestamp.Value) > tolerance.TotalSeconds) return SignatureResult.Expired;

        foreach (var secret in secrets)
        {
            var expected = Convert.FromHexString(Compute(secret, timestamp.Value, body));
            if (signatures.Any(s => CryptographicOperations.FixedTimeEquals(s, expected))) return SignatureResult.Valid;
        }
        return SignatureResult.Mismatch;
    }
}
