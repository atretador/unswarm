using System.Net.Http.Json;

namespace Unswarm.E2ETests;

/// <summary>
/// The auth cookie's Secure attribute follows Auth:CookieSecurePolicy
/// (env Auth__CookieSecurePolicy): Always/https by default, SameAsRequest/http
/// for trusted plain-HTTP deployments. The test host serves plain HTTP, so
/// SameAsRequest must drop the Secure attribute or browsers discard the
/// cookie and the SPA loops back to /login.
/// </summary>
public sealed class AuthCookieSecurePolicyTests
{
    private static async Task<string> LoginAsync(UnswarmApiFactory factory)
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            username = UnswarmApiFactory.AdminUsername,
            password = UnswarmApiFactory.AdminPassword
        });
        Assert.Equal(System.Net.HttpStatusCode.OK, login.StatusCode);

        return Assert.Single(login.Headers.GetValues("Set-Cookie"),
            v => v.StartsWith(".Unswarm.Auth=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DefaultPolicy_IssuesSecureCookie()
    {
        await using var factory = new UnswarmApiFactory();

        var setCookie = await LoginAsync(factory);

        Assert.Contains("; secure", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Always")]
    [InlineData("https")]
    public async Task HttpsPolicy_IssuesSecureCookieOverHttp(string policy)
    {
        await using var factory = new UnswarmApiFactory(cookieSecurePolicy: policy);

        var setCookie = await LoginAsync(factory);

        Assert.Contains("; secure", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("SameAsRequest")]
    [InlineData("http")]
    public async Task HttpPolicy_OmitsSecureCookieOverHttp(string policy)
    {
        await using var factory = new UnswarmApiFactory(cookieSecurePolicy: policy);

        var setCookie = await LoginAsync(factory);

        Assert.DoesNotContain("; secure", setCookie, StringComparison.OrdinalIgnoreCase);
        // Not Secure over HTTP, but the rest of the hardening stays.
        Assert.Contains("; httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
    }
}
