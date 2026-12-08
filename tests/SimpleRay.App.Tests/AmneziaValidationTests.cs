using System.IO;
using SimpleRay.App.Engine;
using SimpleRay.Core.Config;
using SimpleRay.Core.Models;
using SimpleRay.Core.Profiles;

namespace SimpleRay.App.Tests;

public class AmneziaValidationTests
{
    [Theory]
    [InlineData(RoutingMode.Global)]
    [InlineData(RoutingMode.Rule)]
    [InlineData(RoutingMode.Direct)]
    public async Task RealAmneziaBox_AcceptsTunnelAndMixedProbe(RoutingMode mode)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SimpleRay.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var exe = Path.Combine(root.FullName, "src", "SimpleRay.App", "runtime", "core", "amnezia-box.exe");
        Assert.True(File.Exists(exe), "Run scripts/build-amnezia.ps1 before testing.");
        var dir = Path.Combine(Path.GetTempPath(), "sray_awg_check_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var p = WireGuardConfParser.Parse("[Interface]\nPrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\nAddress = 10.8.0.2/32\nJc = 4\nJmin = 40\nJmax = 70\nS1 = 18\nS2 = 22\nS3 = 18\nS4 = 22\nH1 = 123456\nH2 = 234567\nH3 = 345678\nH4 = 456789\nHeaderProtectionKey = AgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgI=\nRandomTrailers = true\nI1 = <b 0x1234>\n[Peer]\nPublicKey = AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=\nPresharedKey = AgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgI=\nEndpoint = 192.0.2.1:51820\nAllowedIPs = 0.0.0.0/0, ::/0\n");
            var normal = ShareLinkParser.Parse("trojan://fake@192.0.2.2:443#Test");
            var routing = new RoutingSettings { Mode = mode, BlockAds = false, DirectGeosite = new(), DirectGeoip = new() };
            await using var engine = new SingBoxEngine(new EngineOptions { ExecutablePath = exe, WorkingDirectory = dir });
            var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
            engine.LogReceived += (_, line) => logs.Enqueue(line);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var (ok, output) = await engine.CheckConfigAsync(SingBoxConfigGenerator.GenerateJson(new[] { p, normal }, routing,
                new GeneratorOptions { Diagnostics = new ProbeListeners(new[] { 10809, 10810 }, "u", "p") }), timeout.Token);
            Assert.True(ok, output);
            (ok, output) = await engine.CheckConfigAsync(SingBoxConfigGenerator.GenerateProbeJson(new[] { p, normal }, new[] { 10809, 10810 }, "u", "p"), timeout.Token);
            Assert.True(ok, output);
            if (mode == RoutingMode.Global)
            {
                // Userspace AWG + an ephemeral loopback listener: no TUN, OS routes or real peer traffic.
                var error = await Record.ExceptionAsync(() => engine.StartAsync(SingBoxConfigGenerator.GenerateProbeJson(new[] { p }, new[] { 0 }, "u", "p"), timeout.Token));
                Assert.True(error is null, string.Join("\n", logs) + "\n" + error);
                Assert.Equal(SimpleRay.Core.Engine.EngineState.Running, engine.State);
                await engine.StopAsync();
                Assert.Equal(SimpleRay.Core.Engine.EngineState.Stopped, engine.State);
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
