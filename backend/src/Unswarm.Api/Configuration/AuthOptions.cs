namespace Unswarm.Api.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string[] ProtectedPaths { get; set; } = [];

    /// <summary>
    /// Secure-policy for the dashboard auth cookie, set via
    /// <c>Auth:CookieSecurePolicy</c> / env var <c>Auth__CookieSecurePolicy</c>.
    /// Accepted values (case-insensitive):
    /// <list type="bullet">
    /// <item><c>Always</c> (alias <c>https</c>) — default, fail-closed: the cookie
    /// is always issued <c>Secure</c>, so browsers only send it over HTTPS
    /// (or loopback). This is the expected setting behind a TLS-terminating
    /// reverse proxy.</item>
    /// <item><c>SameAsRequest</c> (alias <c>http</c>) — the cookie is
    /// <c>Secure</c> only when the request itself is HTTPS. Opt in only for a
    /// trusted HTTP-only deployment (e.g. a private LAN/VPN address reachable
    /// over plain HTTP), where the session cookie necessarily travels
    /// unencrypted.</item>
    /// <item><c>None</c> — never <c>Secure</c>, even over HTTPS. Not recommended.</item>
    /// </list>
    /// Unset/empty means <c>Always</c>; any other value fails startup.
    /// </summary>
    public string CookieSecurePolicy { get; set; } = nameof(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always);

    public Microsoft.AspNetCore.Http.CookieSecurePolicy ResolveCookieSecurePolicy()
    {
        var value = CookieSecurePolicy?.Trim();
        if (string.IsNullOrEmpty(value)
            || value.Equals("Always", StringComparison.OrdinalIgnoreCase)
            || value.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return Microsoft.AspNetCore.Http.CookieSecurePolicy.Always;
        }

        if (value.Equals("SameAsRequest", StringComparison.OrdinalIgnoreCase)
            || value.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            return Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest;
        }

        if (value.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            return Microsoft.AspNetCore.Http.CookieSecurePolicy.None;
        }

        throw new InvalidOperationException(
            $"Invalid {SectionName}:CookieSecurePolicy '{CookieSecurePolicy}'. Expected 'Always' (https, default), " +
            $"'SameAsRequest' (http), or 'None' — e.g. env var {SectionName}__CookieSecurePolicy=SameAsRequest.");
    }
}
