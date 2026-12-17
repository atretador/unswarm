using Microsoft.AspNetCore.Http;
using Unswarm.Api.Configuration;

namespace Unswarm.Tests.Unit;

public sealed class AuthOptionsTests
{
    [Fact]
    public void Default_IsAlways_FailClosed()
    {
        Assert.Equal(CookieSecurePolicy.Always, new AuthOptions().ResolveCookieSecurePolicy());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Unset_IsAlways(string? value)
    {
        var options = new AuthOptions { CookieSecurePolicy = value! };

        Assert.Equal(CookieSecurePolicy.Always, options.ResolveCookieSecurePolicy());
    }

    [Theory]
    [InlineData("Always")]
    [InlineData("always")]
    [InlineData("https")]
    [InlineData("HTTPS")]
    [InlineData(" https ")]
    public void HttpsValues_AreAlways(string value)
    {
        var options = new AuthOptions { CookieSecurePolicy = value };

        Assert.Equal(CookieSecurePolicy.Always, options.ResolveCookieSecurePolicy());
    }

    [Theory]
    [InlineData("SameAsRequest")]
    [InlineData("sameasrequest")]
    [InlineData("http")]
    [InlineData("HTTP")]
    public void HttpValues_AreSameAsRequest(string value)
    {
        var options = new AuthOptions { CookieSecurePolicy = value };

        Assert.Equal(CookieSecurePolicy.SameAsRequest, options.ResolveCookieSecurePolicy());
    }

    [Fact]
    public void None_IsAccepted_ExplicitOptInOnly()
    {
        var options = new AuthOptions { CookieSecurePolicy = "None" };

        Assert.Equal(CookieSecurePolicy.None, options.ResolveCookieSecurePolicy());
    }

    [Theory]
    [InlineData("sometimes")]
    [InlineData("secure")]
    [InlineData("true")]
    public void InvalidValue_ThrowsNamingTheEnvVar(string value)
    {
        var options = new AuthOptions { CookieSecurePolicy = value };

        var ex = Assert.Throws<InvalidOperationException>(() => options.ResolveCookieSecurePolicy());
        Assert.Contains("Auth__CookieSecurePolicy", ex.Message);
    }
}
