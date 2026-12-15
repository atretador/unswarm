namespace Unswarm.Core.Helpers;

/// <summary>
/// Header filtering for requests forwarded from the unswarm /v1 surface to local
/// runtimes and cloud providers. Drops credentials/structural headers that the
/// upstream request builder owns, plus RFC 9110 §7.6.1 hop-by-hop headers
/// (including any header nominated by the Connection header).
/// </summary>
public static class ForwardedHeaderPolicy
{
    private static readonly HashSet<string> BlockedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        // Structural / security — recomputed or replaced per upstream request.
        "Authorization",
        "Content-Type",
        "Content-Length",
        "Host",
        // Hop-by-hop (RFC 9110 §7.6.1) and legacy proxy headers.
        "Connection",
        "Upgrade",
        "HTTP2-Settings",
        "Keep-Alive",
        "TE",
        "Trailer",
        "Transfer-Encoding",
        "Proxy-Connection",
        "Proxy-Authenticate",
        "Proxy-Authorization",
    };

    public static bool IsBlocked(string headerName)
        => string.IsNullOrWhiteSpace(headerName)
           || headerName.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
           || BlockedHeaders.Contains(headerName);

    public static HashSet<string> ParseConnectionTokens(IEnumerable<string> connectionHeaderValues)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in connectionHeaderValues)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;
            foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Length > 0)
                    tokens.Add(token);
            }
        }
        return tokens;
    }

    public static bool ShouldForward(string headerName, IReadOnlySet<string>? connectionNamed = null)
        => !IsBlocked(headerName) && (connectionNamed is null || !connectionNamed.Contains(headerName));

    /// <summary>
    /// Defensive sanitizer for forwarding dictionaries that did not already pass
    /// through OpenAIController.ExtractForwardedHeaders.
    /// </summary>
    public static Dictionary<string, string> Sanitize(IEnumerable<KeyValuePair<string, string>> headers)
    {
        var list = headers.ToList();
        var connectionNamed = ParseConnectionTokens(
            list.Where(kv => kv.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Value));
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in list)
        {
            if (string.IsNullOrEmpty(value) || !ShouldForward(key, connectionNamed))
                continue;
            result.TryAdd(key, value);
        }
        return result;
    }
}
