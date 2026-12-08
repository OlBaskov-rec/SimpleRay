using SimpleRay.Core.Profiles;

namespace SimpleRay.Core.Tests;

public class IncyLinkTests
{
    private const string Prefix = "incy://crypt1/";
    private const string Fixture = "h6ENvSX6kzhiGG_x2js19gzVrEZTPnIzaXgxwqt4VJXQqS2bS2wney7MnqGO1m1XTqCl3E6UuAT-fo7NMjTCbrEfGN77MtK8LFBdrSqhK4rPvp7b82xea4KV0JHxWuM7ImE";
    private const string Url = "https://sub.example.test/profile?x=1&y=2";

    [Fact]
    public void NamedLink_EntersSubscriptionFlow_AndDeduplicatesWithPlainUrl()
    {
        var plan = ImportClassifier.Classify(Url + "\n" + Prefix + Fixture);
        Assert.Equal(Url, Assert.Single(plan.SubscriptionUrls));
        Assert.Empty(plan.ServerText);
        Assert.Equal("Fixture", plan.SubscriptionNames[Url]);
    }

    [Theory]
    [InlineData("6SLEIBT3ai7TJetjamfh4SGmwU9bnUxgSAN5VXtvyYBcF_6UGWeca-QlGg2K3No0fWgpW-14tg")]
    [InlineData("qLKrAk0SjVuhElCts--ObhaAoczzG3qh4lqVYm-Iq7VqxE_0unakKicykTl4G2jIuGnoAWfTeCqRkADa0lOoF_w")]
    [InlineData("bad?url=https://example.test/")]
    [InlineData("short")]
    public void InvalidPayload_IsNeverFetched(string payload)
    {
        var plan = ImportClassifier.Classify(Prefix + payload);
        Assert.True(plan.InvalidIncyLink);
        Assert.Empty(plan.SubscriptionUrls);
        Assert.Empty(plan.ServerText);
    }

    [Fact]
    public void ChangedTag_IsRejectedEvenWhenOtherLinesAreValid()
    {
        var plan = ImportClassifier.Classify(Prefix + Fixture[..^2] + "AQ\n" + Url);
        Assert.True(plan.InvalidIncyLink);
        Assert.Equal(Url, Assert.Single(plan.SubscriptionUrls));
        Assert.Empty(plan.SubscriptionNames);
    }
}
