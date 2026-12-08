using System.IO;
using System.Text.Json;
using SimpleRay.Core.Models;

namespace SimpleRay.App.Infrastructure;

/// <summary>Resolves where bundled binaries, geo data and user data live.</summary>
public static class AppPaths
{
    /// <summary>Folder next to the executable (holds core\ and geo\ when bundled).</summary>
    public static string BaseDir => AppContext.BaseDirectory;

    public static string CoreExe => Path.Combine(BaseDir, "core", "sing-box.exe");
    public static string AmneziaExe => Path.Combine(BaseDir, "core", "amnezia-box.exe");

    public static string CoreForProfiles(IEnumerable<ProfileConfig> profiles) =>
        profiles.Any(p => p.Protocol == ProxyProtocol.AmneziaWG) ? AmneziaExe : CoreExe;

    public static string CoreForConfiguration(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("endpoints", out var endpoints) &&
            endpoints.EnumerateArray().Any(e => e.TryGetProperty("type", out var type) && type.GetString() == "awg")
                ? AmneziaExe : CoreExe;
    }

    /// <summary>Directory containing geoip-*.srs / geosite-*.srs rule-sets.</summary>
    public static string GeoDir => Path.Combine(BaseDir, "geo");

    /// <summary>Test seam: when set, overrides <see cref="DataDir"/> (so stores can use a temp dir).</summary>
    public static string? DataDirOverride { get; set; }

    /// <summary>Per-user data: %AppData%\SimpleRay (or <see cref="DataDirOverride"/> in tests).</summary>
    public static string DataDir
    {
        get
        {
            var dir = DataDirOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleRay");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ProfilesFile => Path.Combine(DataDir, "profiles.json");

    /// <summary>Persisted routing settings (mode, geo presets, per-app rules).</summary>
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    /// <summary>Persisted subscription URLs.</summary>
    public static string SubscriptionsFile => Path.Combine(DataDir, "subscriptions.json");

    /// <summary>Where the generated sing-box config is written at runtime.</summary>
    public static string RuntimeDir
    {
        get
        {
            var dir = Path.Combine(DataDir, "run");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
