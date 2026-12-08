using System.Globalization;
using System.Text.Json.Nodes;

namespace SimpleRay.Core.Profiles;

/// <summary>Allowlisted AWG fields accepted by the pinned amnezia-box endpoint schema.</summary>
public static class AmneziaOptions
{
    private static readonly string[] Numbers = { "jc", "jmin", "jmax", "s1", "s2", "s3", "s4" };
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HeaderProtectionKey"] = "header_protection_key", ["ContentPaddingAddition"] = "content_padding_addition",
        ["RekeyAfterTime"] = "rekey_after_time", ["RekeyTimeout"] = "rekey_timeout",
        ["RejectAfterTime"] = "reject_after_time", ["KeepaliveTimeout"] = "keepalive_timeout",
        ["MaxHandshakeAttempts"] = "max_handshake_attempts", ["RandomTrailers"] = "random_trailers", ["DisableCookies"] = "disable_cookies",
    };

    public static string? JsonName(string key)
    {
        var lower = key.ToLowerInvariant();
        if (Numbers.Contains(lower) || lower is "h1" or "h2" or "h3" or "h4" or "i1" or "i2" or "i3" or "i4" or "i5") return lower;
        return Names.TryGetValue(key, out var name) ? name : null;
    }

    public static JsonNode Value(string name, string value)
    {
        if (Numbers.Contains(name))
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 0 || n > 65535)
                throw new FormatException("Invalid AmneziaWG numeric parameter.");
            return JsonValue.Create(n)!;
        }
        if (name is "random_trailers" or "disable_cookies")
        {
            value = value.ToLowerInvariant() switch { "on" or "1" => "true", "off" or "0" => "false", _ => value };
            if (!bool.TryParse(value, out var flag)) throw new FormatException("Invalid AmneziaWG boolean parameter.");
            return JsonValue.Create(flag)!;
        }
        if (value.Length > 8192 || value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new FormatException("Invalid AmneziaWG parameter.");
        return JsonValue.Create(value)!;
    }
}
