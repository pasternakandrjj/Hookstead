using System.Text.Json;

namespace Hookstead.Api.Stripe;

/// <summary>The few fields of a Stripe event that Hookstead needs. Unknown fields are ignored.</summary>
public sealed record StripeEvent(string Id, string Type, DateTimeOffset Created, JsonElement Object)
{
    public static bool TryParse(string json, out StripeEvent? evt)
    {
        evt = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("created", out var created) || created.ValueKind != JsonValueKind.Number || !created.TryGetInt64(out var unix)
                || !root.TryGetProperty("data", out var data) || !data.TryGetProperty("object", out var obj))
                return false;

            evt = new StripeEvent(id.GetString()!, type.GetString()!, DateTimeOffset.FromUnixTimeSeconds(unix), obj.Clone());
            return evt.Id.Length is > 0 and <= 255;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public string? Str(params string[] path) => Walk(path) is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;

    public long? Long(params string[] path) => Walk(path) is { ValueKind: JsonValueKind.Number } e && e.TryGetInt64(out var v) ? v : null;

    private JsonElement? Walk(string[] path)
    {
        var current = Object;
        foreach (var p in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(p, out current)) return null;
        }
        return current;
    }
}
