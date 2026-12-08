using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using SimpleRay.App.Engine;
using SimpleRay.App.Infrastructure;
using SimpleRay.Core.Config;
using SimpleRay.Core.Models;

namespace SimpleRay.App.Services;

public enum ProbeFailure { None, Timeout, Network, HttpStatus, Engine, PeerInUse }

public sealed record ProbeResult(int? LatencyMs, int Replies, int Attempts, ProbeFailure Failure, int? HttpStatus = null);

/// <summary>
/// Tests application traffic via the running profile's authenticated loopback listener.
/// Disconnected profiles get an isolated temporary engine without a TUN or system routes.
/// </summary>
public sealed class ProxyProbe
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly IProcessLauncher _launcher;
    private readonly string? _coreExe;
    private readonly string _workDir;

    public ProxyProbe(IProcessLauncher? launcher = null, string? coreExe = null, string? workDir = null)
    {
        _launcher = launcher ?? new SystemProcessLauncher();
        _coreExe = coreExe;
        _workDir = workDir ?? Path.Combine(AppPaths.RuntimeDir, "probe");
    }

    private ProfileConfig[] _activeProfiles = [];
    private ProbeListeners? _activeListeners;

    internal ProbeListeners PrepareConnection(IReadOnlyList<ProfileConfig> profiles)
    {
        _activeProfiles = profiles.ToArray();
        return _activeListeners = CreateListeners(profiles.Count);
    }

    internal void EndConnection()
    {
        _activeProfiles = [];
        _activeListeners = null;
    }

    private static ProbeListeners CreateListeners(int count) => new(FreeLoopbackPorts(count),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));

    internal static string AlternateUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Host.Equals("cp.cloudflare.com", StringComparison.OrdinalIgnoreCase)
            ? "https://www.gstatic.com/generate_204" : "https://cp.cloudflare.com/generate_204";

    public async Task<IReadOnlyList<ProbeResult>> MeasureAsync(IReadOnlyList<ProfileConfig> profiles, string testUrl,
        CancellationToken ct = default, IProgress<(int Index, ProbeResult Result)>? progress = null)
    {
        var results = new ProbeResult[profiles.Count];
        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 };
        // One peer identity must never run in competing temporary WireGuard engines.
        var groups = Enumerable.Range(0, profiles.Count).GroupBy(i => profiles[i].Wg is { } wg
            ? "wg:" + wg.PrivateKey : "profile:" + i);
        await Parallel.ForEachAsync(groups, parallel, async (group, token) =>
        {
            foreach (int i in group)
            {
                var failure = await WithProfileAsync(profiles[i], RequestTimeout,
                    async http => results[i] = await SampleAsync(http, testUrl, token).ConfigureAwait(false), token).ConfigureAwait(false);
                if (failure != ProbeFailure.None) results[i] = new(null, 0, 0, failure);
                progress?.Report((i, results[i]));
            }
        }).ConfigureAwait(false);
        return results;
    }

    public async Task<double?> MeasureSpeedAsync(ProfileConfig profile, string url, long maxBytes, TimeSpan maxTime,
        CancellationToken ct = default)
    {
        double? mbps = null;
        await WithProfileAsync(profile, maxTime + RequestTimeout,
            async http => mbps = await DownloadAsync(http, url, maxBytes, maxTime, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return mbps;
    }

    private async Task<ProbeFailure> WithProfileAsync(ProfileConfig profile, TimeSpan timeout, Func<HttpClient, Task> work,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var active = _activeProfiles;
        var listeners = _activeListeners;
        int index = Array.FindIndex(active, p => ReferenceEquals(p, profile) || (p.Raw is { Length: > 0 } && p.Raw == profile.Raw));
        if (index >= 0 && listeners is not null)
        {
            using var handler = CreateHandler(listeners, index);
            using var liveHttp = new HttpClient(handler, disposeHandler: false) { Timeout = timeout };
            await work(liveHttp).ConfigureAwait(false);
            return ProbeFailure.None;
        }
        if (profile.Wg is { } wg && active.Any(p => p.Wg is { } peer && peer.PrivateKey == wg.PrivateKey && peer.PeerPublicKey == wg.PeerPublicKey))
            return ProbeFailure.PeerInUse;

        Directory.CreateDirectory(_workDir);
        var access = CreateListeners(1);
        var configPath = Path.Combine(_workDir, $"probe-{Guid.NewGuid():N}.json");
        IEngineProcess? process = null;
        try
        {
            var profiles = new[] { profile };
            try
            {
                File.WriteAllText(configPath, SingBoxConfigGenerator.GenerateProbeJson(profiles, access.Ports, access.Username, access.Password));
                process = _launcher.Create(_coreExe ?? AppPaths.CoreForProfiles(profiles), $"run -c \"{configPath}\" -D \"{_workDir}\"", _workDir);
                if (!process.Start() || !await WaitForPortAsync(access.Ports[0], process, ct).ConfigureAwait(false))
                    return ProbeFailure.Engine;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return ProbeFailure.Engine;
            }

            using var handler = CreateHandler(access, 0);
            using var http = new HttpClient(handler, disposeHandler: false) { Timeout = timeout };
            await work(http).ConfigureAwait(false);
            return ProbeFailure.None;
        }
        finally
        {
            try { if (process is { HasExited: false }) process.Kill(); } catch (InvalidOperationException) { }
            process?.Dispose();
            try { File.Delete(configPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static SocketsHttpHandler CreateHandler(ProbeListeners access, int index) => new()
    {
        Proxy = new WebProxy($"socks5://127.0.0.1:{access.Ports[index]}") { Credentials = new NetworkCredential(access.Username, access.Password) },
        UseProxy = true, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.Zero,
    };

    internal static async Task<ProbeResult> SampleAsync(HttpClient http, string testUrl, CancellationToken ct)
    {
        var samples = new List<int>(3);
        ProbeFailure failure = ProbeFailure.None;
        int? status = null;
        foreach (var url in new[] { testUrl, AlternateUrl(testUrl), testUrl })
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    samples.Add((int)sw.ElapsedMilliseconds);
                else
                {
                    status = (int)response.StatusCode;
                    failure = ProbeFailure.HttpStatus;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failure = ProbeFailure.Timeout; }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { failure = ProbeFailure.Network; }
        }
        samples.Sort();
        int? latency = samples.Count switch { 0 => null, 2 => (samples[0] + samples[1]) / 2, _ => samples[samples.Count / 2] };
        return new(latency, samples.Count, 3, failure, status);
    }

    /// <summary>Below this much data a speed figure would be noise.</summary>
    private const long MinSpeedSampleBytes = 256 * 1024;

    private static async Task<double?> DownloadAsync(HttpClient http, string url, long maxBytes, TimeSpan maxTime, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cap.CancelAfter(maxTime);
            var buffer = new byte[81920];
            long total = 0;
            var sw = Stopwatch.StartNew();
            try
            {
                int n;
                while (total < maxBytes && (n = await body.ReadAsync(buffer, cap.Token).ConfigureAwait(false)) > 0)
                    total += n;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Hit the time cap: measure what arrived so far.
            }
            sw.Stop();
            return total >= MinSpeedSampleBytes && sw.Elapsed.TotalSeconds > 0
                ? total * 8 / sw.Elapsed.TotalSeconds / 1_000_000
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    /// <summary>Waits until sing-box listens (its inbounds start together) or exits.</summary>
    private static async Task<bool> WaitForPortAsync(int port, IEngineProcess process, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
                return false;
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
                return true;
            }
            catch (SocketException)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        return false;
    }

    /// <summary>Distinct free loopback ports (all held open together so none repeats).</summary>
    internal static int[] FreeLoopbackPorts(int count)
    {
        var listeners = new List<TcpListener>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                listeners.Add(l);
            }
            return listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToArray();
        }
        finally
        {
            foreach (var l in listeners) l.Stop();
        }
    }
}
