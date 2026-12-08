using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SimpleRay.Core.Config;
using SimpleRay.Core.Models;
using SimpleRay.Core.Profiles;
using Xunit;

namespace SimpleRay.Core.Tests;

public class AmneziaImportTests
{
    private const string Conf = "[Interface]\nPrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\nAddress = 10.8.0.2/32\nJc = 4\nJmin = 40\nJmax = 70\nS1 = 18\nS2 = 22\nH1 = 123456\nH2 = 234567\nH3 = 345678\nH4 = 456789\nI1 = <b 0x1234>\n[Peer]\nPublicKey = AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=\nPresharedKey = AgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgI=\nEndpoint = 192.0.2.1:51820\nAllowedIPs = 0.0.0.0/0, ::/0\nPersistentKeepalive = 25\n";

    private static string Encode(string json, bool compress)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        if (!compress) return "vpn://" + Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var output = new MemoryStream();
        output.Write(new[] { (byte)(bytes.Length >> 24), (byte)(bytes.Length >> 16), (byte)(bytes.Length >> 8), (byte)bytes.Length });
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, true)) z.Write(bytes);
        return "vpn://" + Convert.ToBase64String(output.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string Export(string conf) => JsonSerializer.Serialize(new
    {
        description = "Test AWG", defaultContainer = "amnezia-awg",
        containers = new[] { new { container = "amnezia-awg", awg = new { last_config = JsonSerializer.Serialize(new { config = conf }) } } }
    });

    [Fact]
    public void CompressedSizeAndTruncation_AreBounded()
    {
        var link = Encode(Export(Conf), true);
        Assert.False(ShareLinkParser.TryParse(link[..^12], out _));
        var b64 = link[6..].Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '='));
        bytes[0] = 127;
        Assert.False(ShareLinkParser.TryParse("vpn://" + Convert.ToBase64String(bytes), out _));
    }

    [Theory]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void ExportedBooleanSyntax_IsAccepted(string value, bool expected)
    {
        var link = Encode(Export(Conf.Replace("I1 =", "RandomTrailers = " + value + "\nI1 =")), true);
        var p = ShareLinkParser.Parse(link);
        Assert.Equal(expected, SingBoxConfigGenerator.Generate(p, new RoutingSettings())["endpoints"]![0]!["random_trailers"]!.GetValue<bool>());
    }

    [Fact]
    public void AwgNewFields_SurviveImportAndSerialization()
    {
        var conf = Conf.Replace("I1 =", "HeaderProtectionKey = AgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgI=\nRandomTrailers = true\nS3 = 0\nS4 = 0\nI1 =");
        var p = ShareLinkParser.Parse(Encode(Export(conf), true));
        var saved = JsonSerializer.Deserialize<ProfileConfig>(JsonSerializer.Serialize(p))!;
        var endpoint = SingBoxConfigGenerator.Generate(saved, new RoutingSettings())["endpoints"]![0]!;
        Assert.True(endpoint["random_trailers"]!.GetValue<bool>());
        Assert.Equal(0, endpoint["s3"]!.GetValue<int>());
        Assert.Equal("AgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgI=", endpoint["header_protection_key"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VpnLink_ImportsThroughExistingPipeline(bool compress)
    {
        var link = Encode(Export(Conf), compress);
        var plan = ImportClassifier.Classify(link);
        Assert.Empty(plan.SubscriptionUrls);
        var profile = Assert.Single(ProfileImporter.Import(plan.ServerText, Array.Empty<ProfileConfig>()).New);
        Assert.Equal("AmneziaWG", profile.Protocol.ToString());
        Assert.True(profile.IsUdpBased);
        Assert.Equal("Test AWG", profile.Tag);
        Assert.Equal("192.0.2.1", profile.Server);
        Assert.Equal(51820, profile.Port);
        Assert.Equal(link, profile.Raw);
        Assert.Empty(ProfileImporter.Import(link, new[] { profile }).New);
        var config = SingBoxConfigGenerator.Generate(profile, new RoutingSettings());
        var endpoint = config["endpoints"]![0]!;
        Assert.Equal("awg", endpoint["type"]!.GetValue<string>());
        Assert.Equal(4, endpoint["jc"]!.GetValue<int>());
        Assert.Equal("123456", endpoint["h1"]!.GetValue<string>());
        Assert.Equal("<b 0x1234>", endpoint["i1"]!.GetValue<string>());
        Assert.Equal(profile.Wg!.PreSharedKey, endpoint["peers"]![0]!["preshared_key"]!.GetValue<string>());
        Assert.Null(endpoint["peers"]![0]!["pre_shared_key"]);
        var saved = JsonSerializer.Deserialize<ProfileConfig>(JsonSerializer.Serialize(profile))!;
        Assert.Equal(config.ToJsonString(), SingBoxConfigGenerator.Generate(saved, new RoutingSettings()).ToJsonString());
    }

    [Fact]
    public void Conf_PreservesObfuscation_AndProbeUsesAwg()
    {
        var p = Assert.Single(SubscriptionParser.Parse(Conf));
        Assert.Equal("AmneziaWG", p.Protocol.ToString());
        var probe = SingBoxConfigGenerator.GenerateProbe(new[] { p }, new[] { 10809 }, "u", "p");
        Assert.Equal("awg", probe["endpoints"]![0]!["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("vpn://garbage")]
    [InlineData("vpn://////")]
    [InlineData("vpn://e30")]
    [InlineData("vpn://W10")]
    public void InvalidInput_DoesNotThrowOrImport(string link)
    {
        Assert.False(ShareLinkParser.TryParse(link, out _));
        Assert.Empty(SubscriptionParser.Parse(link));
    }

    [Fact]
    public void UnsupportedContainer_DoesNotBecomeWireGuard()
    {
        Assert.False(ShareLinkParser.TryParse(Encode("{\"containers\":[{\"container\":\"amnezia-openvpn\"}]}", true), out _));
    }

    [Fact]
    public void InvalidAwgParameter_IsNotSilentlyDropped()
    {
        Assert.Empty(SubscriptionParser.Parse(Conf.Replace("Jc = 4", "Jc = nope")));
    }
}
