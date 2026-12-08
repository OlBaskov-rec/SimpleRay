using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleRay.Core.Profiles;

internal static class IncyLink
{
    internal const string Prefix = "incy://crypt1/";
    // Public interoperability constant from @incy/link-encoder 1.3.0 (MIT).
    private static readonly byte[] Key = Convert.FromHexString("F6D40EA0C8A8899D7C682D09BA0D4165DFE2B3DD45E6BB3E25CB233CF00C2462");

    internal static bool TryDecode(string link, out string url, out string? name)
    {
        url = "";
        name = null;
        if (!link.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || link.Length > 32768)
            return false;
        var payload = link[Prefix.Length..].TrimEnd('/');
        if (payload.Length < 39 || !payload.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return false;
        try
        {
            var b64 = payload.Replace('-', '+').Replace('_', '/');
            var wire = Convert.FromBase64String(b64.PadRight((b64.Length + 3) / 4 * 4, '='));
            var clear = new byte[wire.Length - 28];
            try
            {
                using var aes = new AesGcm(Key, 16);
                aes.Decrypt(wire.AsSpan(0, 12), wire.AsSpan(12, clear.Length), wire.AsSpan(wire.Length - 16), clear);
                using var document = JsonDocument.Parse(clear);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out var v) ||
                    v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int version) || version != 1 ||
                    !root.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String ||
                    u.GetString() is not { } address || address.Any(char.IsControl) ||
                    !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                    uri.Host.Length == 0) return false;

                if (root.TryGetProperty("n", out var n) && n.ValueKind == JsonValueKind.String &&
                    n.GetString()?.Trim() is { Length: > 0 and <= 128 } title && !title.Any(char.IsControl))
                    name = title;
                url = address;
                return true;
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
