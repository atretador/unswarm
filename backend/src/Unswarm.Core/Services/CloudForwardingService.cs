using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Unswarm.Core.Contracts;
using Unswarm.Core.Helpers;
using LogLevel = Unswarm.Core.Models.LogLevel;

namespace Unswarm.Core.Services;

/// <summary>
/// Unqueued cloud LLM forwarding service. Proxies requests to cloud providers,
/// bypassing the local scheduler entirely. Uses a global concurrency cap to
/// prevent runaway parallel upstream connections.
/// </summary>
public sealed class CloudForwardingService : ICloudForwardingService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogStore _logStore;
    private readonly IClock _clock;
    private readonly ILogger<CloudForwardingService> _logger;
    private readonly SemaphoreSlim _concurrencyCap = new(8, 8);

    public CloudForwardingService(
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory,
        ILogStore logStore,
        IClock clock,
        ILogger<CloudForwardingService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _scopeFactory = scopeFactory;
        _logStore = logStore;
        _clock = clock;
        _logger = logger;
    }

    public async Task<CloudForwardResponse> ForwardAsync(
        string modelId,
        string requestBody,
        string requestPath,
        bool isStreaming,
        CancellationToken ct,
        Dictionary<string, string>? forwardedHeaders = null)
    {
        var startTime = _clock.UtcNow;

        // Never forward an empty body upstream — providers answer with an opaque
        // 422 that hides which hop lost the payload.
        if (string.IsNullOrWhiteSpace(requestBody))
        {
            _logStore.Enqueue(LogLevel.Warn, "cloud-proxy",
                $"Empty request body for model {modelId}");
            return new CloudForwardResponse
            {
                StatusCode = 400,
                ContentType = "application/json",
                Body = ToErrorStream(400, "Request body is empty")
            };
        }

        // ── 1. Parse model id ──────────────────────────────────────────
        // Format: cloud/<providerName>/<rest-of-model>
        var rest = modelId["cloud/".Length..]; // skip "cloud/"
        var slashIdx = rest.IndexOf('/');
        if (slashIdx < 0)
        {
            _logStore.Enqueue(LogLevel.Warn, "cloud-proxy",
                $"Invalid cloud model id: {modelId}");
            return new CloudForwardResponse
            {
                StatusCode = 400,
                ContentType = "application/json",
                Body = ToErrorStream(400, $"Invalid cloud model id: {modelId}")
            };
        }

        var providerName = rest[..slashIdx];
        var upstreamModel = rest[(slashIdx + 1)..];

        // ── 2. Resolve provider via scoped store ───────────────────────
        string providerBaseUrl;
        string providerId;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ICloudProviderStore>();
            var provider = await store.GetByNameAsync(providerName, ct);
            if (provider is null)
            {
                _logStore.Enqueue(LogLevel.Warn, "cloud-proxy",
                    $"Cloud provider '{providerName}' not found for model {modelId}");
                return new CloudForwardResponse
                {
                    StatusCode = 404,
                    ContentType = "application/json",
                    Body = ToErrorStream(404, $"Cloud provider '{providerName}' not found")
                };
            }

            providerBaseUrl = provider.BaseUrlFull;
            providerId = provider.Id;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve cloud provider {Provider}", providerName);
            _logStore.Enqueue(LogLevel.Error, "cloud-proxy",
                $"Failed to resolve cloud provider '{providerName}': {ex.Message}");
            return new CloudForwardResponse
            {
                StatusCode = 500,
                ContentType = "application/json",
                Body = ToErrorStream(500, "Internal error resolving cloud provider")
            };
        }

        // ── 3. Decrypt API key ─────────────────────────────────────────
        string apiKey;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ICloudProviderStore>();
            var decrypted = await store.GetApiKeyAsync(providerId, ct);
            if (string.IsNullOrEmpty(decrypted))
            {
                _logStore.Enqueue(LogLevel.Error, "cloud-proxy",
                    $"API key for provider '{providerName}' is empty or could not be decrypted");
                return new CloudForwardResponse
                {
                    StatusCode = 500,
                    ContentType = "application/json",
                    Body = ToErrorStream(500, $"Failed to decrypt API key for provider '{providerName}'")
                };
            }
            apiKey = decrypted;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to decrypt API key for provider {Provider}", providerName);
            _logStore.Enqueue(LogLevel.Error, "cloud-proxy",
                $"Failed to decrypt API key for provider '{providerName}': {ex.Message}");
            return new CloudForwardResponse
            {
                StatusCode = 500,
                ContentType = "application/json",
                Body = ToErrorStream(500, $"Failed to decrypt API key for provider '{providerName}'")
            };
        }

        // ── 4. Concurrency cap ─────────────────────────────────────────
        if (!await _concurrencyCap.WaitAsync(TimeSpan.FromSeconds(30), ct))
        {
            _logStore.Enqueue(LogLevel.Warn, "cloud-proxy",
                $"Cloud provider concurrency limit exceeded for {providerName}");
            return new CloudForwardResponse
            {
                StatusCode = 503,
                ContentType = "application/json",
                Body = ToErrorStream(503, "Cloud provider concurrency limit exceeded")
            };
        }

        // Ownership note: HttpResponseMessage.Dispose() also disposes its
        // content stream. For streaming we must NOT dispose the message here —
        // the caller is still going to read the body — so ownership of the
        // message transfers to the returned stream (see ResponseOwningStream).
        HttpResponseMessage? upstreamResponse = null;
        try
        {
            string rewrittenBody;
            try
            {
                rewrittenBody = RewriteModelField(requestBody, upstreamModel);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to rewrite model field in request body for {Provider}", providerName);
                // Forward the original body if rewriting fails — the upstream
                // provider will reject an unknown model, but we should not block.
                rewrittenBody = requestBody;
            }

            // ── 6. Build upstream request ───────────────────────────────
            // Base URL is the full API root (e.g. "https://api.openai.com/v1" or
            // "https://opencode.ai/zen/v1"). requestPath arrives as "/v1/..." from
            // the ASP.NET router, so strip the /v1 prefix to avoid doubling.
            var apiPath = requestPath.StartsWith("/v1/", StringComparison.Ordinal)
                ? requestPath["/v1".Length..]
                : requestPath;
            var upstreamUrl = providerBaseUrl.TrimEnd('/') + apiPath;

            var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, upstreamUrl)
            {
                Content = new StringContent(rewrittenBody, Encoding.UTF8, "application/json")
            };
            upstreamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            // Forward client headers after stripping structural/security and
            // hop-by-hop headers. The provider credential above is never replaced.
            if (forwardedHeaders is not null)
            {
                foreach (var (key, value) in ForwardedHeaderPolicy.Sanitize(forwardedHeaders))
                {
                    upstreamRequest.Headers.TryAddWithoutValidation(key, value);
                }
            }

            // ── 7. Send and relay response ──────────────────────────────
            var client = _httpClientFactory.CreateClient("cloud-provider");
            upstreamResponse = await client.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);

            var statusCode = (int)upstreamResponse.StatusCode;
            var contentType = upstreamResponse.Content.Headers.ContentType?.MediaType
                              ?? "application/json";

            var elapsedMs = (long)(_clock.UtcNow - startTime).TotalMilliseconds;
            _logStore.Enqueue(LogLevel.Info, "cloud-proxy",
                $"Cloud request complete: provider={providerName}, model={upstreamModel}, " +
                $"status={statusCode}, stream={isStreaming}, duration={elapsedMs}ms");

            if (isStreaming)
            {
                // For streaming: return the raw response stream wrapped with its
                // owning HttpResponseMessage. The caller (controller) pipes and
                // disposes; disposing the wrapper releases both the connection
                // and the message. Disposing the message here instead would free
                // the pooled connection while the caller still reads it.
                var stream = await upstreamResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                return new CloudForwardResponse
                {
                    StatusCode = statusCode,
                    ContentType = contentType,
                    Body = new ResponseOwningStream(stream, upstreamResponse)
                };
            }

            // Non-streaming: buffer the full response into a MemoryStream
            // so we can dispose the HttpResponseMessage properly.
            try
            {
                var bodyStream = await upstreamResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffered = new MemoryStream();
                await bodyStream.CopyToAsync(buffered, ct).ConfigureAwait(false);
                buffered.Position = 0;

                return new CloudForwardResponse
                {
                    StatusCode = statusCode,
                    ContentType = contentType,
                    Body = buffered
                };
            }
            finally
            {
                upstreamResponse.Dispose();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client disconnected — no error body needed.
            upstreamResponse?.Dispose();
            _logStore.Enqueue(LogLevel.Warn, "cloud-proxy",
                $"Cloud request cancelled: provider={providerName}, model={upstreamModel}");
            return new CloudForwardResponse { StatusCode = 499, ContentType = "application/json" };
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // Upstream timeout (HttpClient timeout or cancellation not from caller).
            upstreamResponse?.Dispose();
            _logger.LogWarning(ex, "Cloud provider request timed out: {Provider}/{Model}",
                providerName, upstreamModel);
            _logStore.Enqueue(LogLevel.Warn, "cloud-proxy",
                $"Cloud request timed out: provider={providerName}, model={upstreamModel}");
            return new CloudForwardResponse
            {
                StatusCode = 504,
                ContentType = "application/json",
                Body = ToErrorStream(504, "Cloud provider request timed out")
            };
        }
        catch (HttpRequestException ex)
        {
            // Connection / TLS failure.
            _logger.LogError(ex, "Cloud provider connection failed: {Provider}/{Model}",
                providerName, upstreamModel);
            _logStore.Enqueue(LogLevel.Error, "cloud-proxy",
                $"Cloud connection failed: provider={providerName}, model={upstreamModel}, error={ex.Message}");
            return new CloudForwardResponse
            {
                StatusCode = 502,
                ContentType = "application/json",
                Body = ToErrorStream(502, "Cloud provider connection failed")
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error forwarding to cloud provider {Provider}/{Model}",
                providerName, upstreamModel);
            _logStore.Enqueue(LogLevel.Error, "cloud-proxy",
                $"Cloud forward error: provider={providerName}, model={upstreamModel}, error={ex.Message}");
            return new CloudForwardResponse
            {
                StatusCode = 500,
                ContentType = "application/json",
                Body = ToErrorStream(500, "Internal error forwarding to cloud provider")
            };
        }
        finally
        {
            _concurrencyCap.Release();
        }
    }

    /// <summary>
    /// Rewrites the "model" field in a JSON request body to the upstream model id.
    /// Uses <see cref="JsonNode"/> for mutable DOM access (no allocation of full document).
    /// </summary>
    private static string RewriteModelField(string requestBody, string upstreamModel)
    {
        var node = JsonNode.Parse(requestBody);
        if (node is null)
            return requestBody;

        if (node["model"] is not null)
        {
            node["model"] = upstreamModel;
        }

        return node.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    /// <summary>
    /// Creates a <see cref="MemoryStream"/> containing an OpenAI-compatible error JSON body.
    /// Stream position is reset to 0 for immediate reading.
    /// </summary>
    private static MemoryStream ToErrorStream(int status, string message)
    {
        var errorJson = JsonSerializer.Serialize(new
        {
            error = new
            {
                message,
                type = status switch
                {
                    404 => "not_found",
                    502 => "upstream_error",
                    503 => "upstream_error",
                    504 => "upstream_timeout",
                    _ => "error"
                },
                code = status
            }
        });

        var stream = new MemoryStream(Encoding.UTF8.GetBytes(errorJson));
        stream.Position = 0;
        return stream;
    }
}

/// <summary>
/// Stream decorator that owns both the upstream content stream and the
/// HttpResponseMessage that produced it. Disposing the wrapper releases both.
/// Required because HttpResponseMessage.Dispose() disposes its content stream —
/// so for streamed responses the message's ownership must transfer to whoever
/// consumes the body, otherwise the pooled HTTP connection is released while
/// the body is still being read (concurrent readers on one connection).
/// </summary>
file sealed class ResponseOwningStream(Stream inner, HttpResponseMessage response) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => inner.ReadAsync(buffer, offset, count, ct);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => inner.ReadAsync(buffer, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            response.Dispose();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        response.Dispose();
    }
}
