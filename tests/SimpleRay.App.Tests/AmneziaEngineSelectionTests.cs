using SimpleRay.App.Infrastructure;
using SimpleRay.Core.Models;
using Xunit;

namespace SimpleRay.App.Tests;

public class AmneziaEngineSelectionTests
{
    [Fact]
    public void MixedGroupUsesAmnezia_OrdinaryGroupUsesSingBox()
    {
        var awg = new ProfileConfig { Protocol = ProxyProtocol.AmneziaWG };
        var normal = new ProfileConfig { Protocol = ProxyProtocol.VLESS };
        Assert.Equal(AppPaths.AmneziaExe, AppPaths.CoreForProfiles(new[] { normal, awg }));
        Assert.Equal(AppPaths.CoreExe, AppPaths.CoreForProfiles(new[] { normal }));
        Assert.Equal(AppPaths.AmneziaExe, AppPaths.CoreForConfiguration("{\"endpoints\":[{\"type\":\"awg\"}]}"));
        Assert.Equal(AppPaths.CoreExe, AppPaths.CoreForConfiguration("{\"outbounds\":[{\"type\":\"vless\",\"tag\":\"awg\"}]}"));
    }
}
