using System.IO.Compression;
using System.Text.Json;
using SimpleRay.Core.Models;

namespace SimpleRay.Core.Profiles;

/// <summary>Amnezia vpn:// export: base64url of JSON or Qt qCompress (big-endian size + zlib).</summary>
public static class AmneziaLinkParser
{
    private const int MaxBytes = 1024 * 1024;

    public static ProfileConfig Parse(string link)
    {
        if (!link.StartsWith("vpn://", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Not an Amnezia link.");
        try
        {
            var payload = link[6..];
            if (payload.Length > MaxBytes * 2) throw new FormatException("Amnezia export is too large.");
            payload = payload.Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var bytes = Convert.FromBase64String(payload);
            if (bytes.Length == 0) throw new FormatException("Empty Amnezia export.");
            if (bytes[0] != (byte)'{')
            {
                if (bytes.Length < 6) throw new FormatException("Truncated Amnezia export.");
                long size = ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3];
                if (size <= 0 || size > MaxBytes) throw new FormatException("Invalid Amnezia export size.");
                using var input = new MemoryStream(bytes, 4, bytes.Length - 4);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                bytes = new byte[(int)size];
                zlib.ReadExactly(bytes);
                if (zlib.ReadByte() != -1) throw new FormatException("Amnezia export exceeds declared size.");
            }
            if (bytes.Length > MaxBytes) throw new FormatException("Amnezia export is too large.");
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("containers", out var containers) || containers.ValueKind != JsonValueKind.Array)
                throw new FormatException("Amnezia export has no containers.");
            var preferred = Text(root, "defaultContainer");
            var candidates = containers.EnumerateArray().Where(c => Text(c, "container") is "amnezia-awg" or "amnezia-wireguard").ToList();
            var selected = candidates.FirstOrDefault(c => Text(c, "container") == preferred);
            if (selected.ValueKind == JsonValueKind.Undefined && candidates.Count == 1) selected = candidates[0];
            if (selected.ValueKind == JsonValueKind.Undefined) throw new FormatException("No unambiguous supported Amnezia container.");
            bool awg = Text(selected, "container") == "amnezia-awg";
            if (!selected.TryGetProperty(awg ? "awg" : "wireguard", out var settings) || Text(settings, "last_config") is not { } last)
                throw new FormatException("Amnezia export has no client configuration.");
            using var config = JsonDocument.Parse(last);
            var conf = Text(config.RootElement, "config") ?? throw new FormatException("Amnezia client configuration is missing.");
            var profile = WireGuardConfParser.Parse(conf);
            if (awg) profile.Protocol = ProxyProtocol.AmneziaWG;
            profile.Tag = Text(root, "description") ?? profile.Tag;
            profile.Raw = link;
            return profile;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or InvalidOperationException)
        {
            // Do not leak JSON, private keys or the original link in an import error.
            throw new FormatException("Invalid Amnezia export.");
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
