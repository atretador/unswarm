using Unswarm.Core.Helpers;

namespace Unswarm.Tests.Unit;

public sealed class ForwardedHeaderPolicyTests
{
    [Theory]
    [InlineData("Authorization")]
    [InlineData("Content-Length")]
    [InlineData("Content-Type")]
    [InlineData("Host")]
    [InlineData("Connection")]
    [InlineData("Upgrade")]
    [InlineData("HTTP2-Settings")]
    [InlineData("Keep-Alive")]
    [InlineData("TE")]
    [InlineData("Trailer")]
    [InlineData("Transfer-Encoding")]
    [InlineData("Proxy-Connection")]
    [InlineData("Proxy-Authenticate")]
    [InlineData("Proxy-Authorization")]
    [InlineData("X-Forwarded-For")]
    public void ShouldForward_BlockedHeader_ReturnsFalse(string header)
    {
        Assert.False(ForwardedHeaderPolicy.ShouldForward(header));
    }

    [Fact]
    public void Sanitize_RemovesConnectionNamedHeadersAndKeepsFirstValue()
    {
        var headers = new Dictionary<string, string>
        {
            ["Connection"] = "Upgrade, X-Hop",
            ["X-Hop"] = "drop",
            ["Authorization"] = "Bearer caller",
            ["X-Keep"] = "first",
            ["Accept"] = "application/json"
        };

        var result = ForwardedHeaderPolicy.Sanitize(headers);

        Assert.Equal(2, result.Count);
        Assert.Equal("first", result["X-Keep"]);
        Assert.Equal("application/json", result["Accept"]);
    }
}
