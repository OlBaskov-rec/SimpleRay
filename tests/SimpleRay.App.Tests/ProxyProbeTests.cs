using System.IO;
using System.Net;
using System.Net.Sockets;
using SimpleRay.App.Engine;
using SimpleRay.Core.Config;
using SimpleRay.Core.Models;
using System.Net.Http;
using SimpleRay.App.Services;

namespace SimpleRay.App.Tests;

public class ProxyProbeTests
{
    private sealed class Handler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Hosts { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(respond(Hosts.Count));
        }
    }

    [Fact]
    public async Task PartialTimeout_ReportsTwoOfThreeAndTestsAnotherHost()
    {
        using var handler = new Handler(i => i == 1 ? throw new TaskCanceledException() : new(HttpStatusCode.NoContent));
        using var http = new HttpClient(handler);
        var result = await ProxyProbe.SampleAsync(http, "https://example.com/check", default);
        Assert.Equal(2, result.Replies);
        Assert.Equal(3, result.Attempts);
        Assert.NotNull(result.LatencyMs);
        Assert.Equal(ProbeFailure.Timeout, result.Failure);
        Assert.Equal(new[] { "example.com", "cp.cloudflare.com", "example.com" }, handler.Hosts);
    }

    [Fact]
    public async Task RealCore_ProbesOfflineAndReusesRunningListener()
    {
        var temp = Directory.CreateTempSubdirectory("sr-probe-");
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var responder = ServeSamplesAsync(upstream, limit.Token);
        try
        {
            var profile = new ProfileConfig { Protocol = ProxyProtocol.Socks, Server = "127.0.0.1", Port = ((IPEndPoint)upstream.LocalEndpoint).Port };
            var profiles = new[] { profile };
            string exe = WindowXaml.FindSource("src/SimpleRay.App/runtime/core/sing-box.exe");
            const string page = "http://192.0.2.10/check";
            var offline = new ProxyProbe(coreExe: exe, workDir: temp.FullName);
            Assert.Equal(2, (await offline.MeasureAsync(profiles, page, limit.Token)).Single().Replies);
            Assert.Empty(temp.GetFiles("probe-*.json"));

            // A second executable cannot start. Successful requests must traverse the live listener.
            var live = new ProxyProbe(coreExe: Path.Combine(temp.FullName, "missing.exe"), workDir: temp.FullName);
            var access = live.PrepareConnection(profiles);
            await using var core = new SingBoxEngine(new EngineOptions { ExecutablePath = exe, WorkingDirectory = temp.FullName });
            await core.StartAsync(SingBoxConfigGenerator.GenerateProbeJson(profiles, access.Ports, access.Username, access.Password), limit.Token);
            Assert.Equal(2, (await live.MeasureAsync(profiles, page, limit.Token)).Single().Replies);
            await core.StopAsync();
            live.EndConnection();
            var failed = (await live.MeasureAsync(profiles, page, limit.Token)).Single();
            Assert.Equal(ProbeFailure.Engine, failed.Failure);
            Assert.Equal(0, failed.Attempts);
        }
        finally
        {
            limit.Cancel();
            try { await responder; } catch (OperationCanceledException) { }
            upstream.Stop();
            temp.Delete(true);
        }
    }

    // Local SOCKS5 server. Answer the sample HTTP page; refuse the alternate (HTTPS) connection.
    // No tunnel, upstream DNS or external HTTP destination is needed for either path.
    private static async Task ServeSamplesAsync(TcpListener server, CancellationToken ct)
    {
        while (true)
        {
            using var socket = await server.AcceptTcpClientAsync(ct);
            using var stream = socket.GetStream();
            async Task<byte[]> Read(int count)
            {
                var bytes = new byte[count];
                await stream.ReadExactlyAsync(bytes, ct);
                return bytes;
            }

            var greeting = await Read(2);
            await Read(greeting[1]);
            await stream.WriteAsync(new byte[] { 5, 0 }, ct);
            var request = await Read(4);
            var addressLength = request[3] switch { 1 => 4, 4 => 16, 3 => (await Read(1))[0], _ => throw new InvalidDataException() };
            await Read(addressLength);
            var port = await Read(2);
            bool allow = port[0] == 0 && port[1] == 80;
            await stream.WriteAsync(new byte[] { 5, (byte)(allow ? 0 : 5), 0, 1, 127, 0, 0, 1, 0, 0 }, ct);
            if (!allow) continue;
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
        }
    }

    [Fact]
    public async Task RejectedHttp_DiffersFromTimeout_AndCancellationPropagates()
    {
        using var handler = new Handler(_ => new(HttpStatusCode.Forbidden));
        using var http = new HttpClient(handler);
        var result = await ProxyProbe.SampleAsync(http, "https://example.com", default);
        Assert.Null(result.LatencyMs);
        Assert.Equal(403, result.HttpStatus);
        Assert.Equal(ProbeFailure.HttpStatus, result.Failure);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProxyProbe.SampleAsync(http, "https://example.com", new CancellationToken(true)));
    }
}
