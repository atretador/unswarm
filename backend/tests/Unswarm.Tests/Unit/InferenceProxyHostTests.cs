using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Unswarm.Core.Contracts;
using Unswarm.Core.Models;
using Unswarm.Core.Services;
using Unswarm.Tests.Fakes;

namespace Unswarm.Tests.Unit;

/// <summary>
/// Host-path inference proxy tests: a benchmark on a REGISTERED container must hit
/// that container (via RegisteredRuntimeId label OR image/display-name fallback).
/// </summary>
public sealed class InferenceProxyHostTests
{
    private readonly FakeContainerRegistry _containerRegistry = new();
    private readonly FakeDockerController _host = new();
    private readonly FakeHealthChecker _healthChecker = new();

    private InferenceProxy CreateProxy() => new(
        _host,
        _healthChecker,
        new LoggerFactory().CreateLogger<InferenceProxy>(),
        NullServiceProvider.Instance,
        Options.Create(new ContainerHostOptions()),
        _containerRegistry);

    private async Task<(string RegId, string ModelId)> SeedHostRegisteredContainer(
        string image = "vllm-serve",
        string displayName = "vllm-serve")
    {
        var reg = new RegisteredRuntime
        {
            Id = "reg-host-1",
            DisplayName = displayName,
            Image = image,
            Agent = "host",
            Status = ContainerRegistrationStatus.Ready,
            MappedPort = 8080,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _containerRegistry.CreateAsync(reg);

        var model = new ModelDefinition
        {
            Id = "llama-3-8b",
            Name = "llama-3-8b",
            Status = ModelStatus.Ready,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _containerRegistry.AddModelMappingAsync(reg.Id, model.Id);
        return (reg.Id, model.Id);
    }

    private static InferenceRequest MakeRequest(string modelName)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            ModelName = modelName,
            OriginalJson = """{"model":"llama-3-8b","messages":[{"role":"user","content":"hello"}],"max_tokens":16}""",
            IsStreaming = false,
            Priority = 0,
            EnqueuedAt = DateTimeOffset.UtcNow,
            Tcs = new TaskCompletionSource<InferenceResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
            TargetId = ExecutionTarget.HostId
        };

    /// <summary>
    /// G1: a host benchmark on a REGISTERED container must hit that container.
    /// The fake's ListedContainers carries the RegisteredRuntimeId label (as the
    /// real DockerController.ListContainersAsync would from the unswarm.registry label).
    /// </summary>
    [Fact]
    public async Task InvokeAsync_HostRegisteredContainer_MatchesByRegisteredRuntimeId()
    {
        var (regId, _) = await SeedHostRegisteredContainer();

        // Point the proxy at a local TCP listener so the HTTP hop succeeds; we only
        // assert the container was selected (health check ran on its port).
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        _host.ListedContainers =
        [
            new ContainerInfo
            {
                Id = "host-c1",
                ModelId = "vllm-serve",
                ModelName = "vllm-serve",
                Status = ContainerStatus.Running,
                Port = port,
                RegisteredRuntimeId = regId
            }
        ];

        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            // Consume and respond minimally so the proxy returns a response.
            var stream = client.GetStream();
            var buf = new byte[4096];
            _ = await stream.ReadAsync(buf.AsMemory(0, buf.Length));
            var body = """{"id":"host-ok","choices":[],"usage":{"completion_tokens":3}}""";
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {System.Text.Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
            var bytes = System.Text.Encoding.UTF8.GetBytes(response);
            await stream.WriteAsync(bytes);
        });

        var proxy = CreateProxy();
        var response = await proxy.InvokeAsync(MakeRequest("llama-3-8b"));

        Assert.Equal(200, response.StatusCode);
        Assert.Contains(port, _healthChecker.CheckedPorts);
    }

    [Fact]
    public async Task InvokeAsync_LocalForwarding_StripsHopByHopHeadersAndRecomputesContentLength()
    {
        var (regId, _) = await SeedHostRegisteredContainer();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _host.ListedContainers =
        [
            new ContainerInfo
            {
                Id = "host-hop",
                ModelId = "vllm-serve",
                ModelName = "vllm-serve",
                Status = ContainerStatus.Running,
                Port = port,
                RegisteredRuntimeId = regId
            }
        ];

        var capturedRequest = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                using var buffer = new MemoryStream();
                var chunk = new byte[1024];
                int headerEnd = -1;
                int contentLength = -1;
                while (true)
                {
                    var read = await stream.ReadAsync(chunk);
                    if (read <= 0) break;
                    buffer.Write(chunk, 0, read);
                    var bytes = buffer.ToArray();
                    if (headerEnd < 0)
                    {
                        var text = Encoding.ASCII.GetString(bytes);
                        var idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (idx >= 0)
                        {
                            headerEnd = idx + 4;
                            foreach (var line in text[..idx].Split("\r\n"))
                            {
                                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    contentLength = int.Parse(line["Content-Length:".Length..].Trim());
                            }
                        }
                    }
                    if (headerEnd >= 0 && (contentLength < 0 || bytes.Length >= headerEnd + contentLength))
                        break;
                }
                capturedRequest.TrySetResult(Encoding.UTF8.GetString(buffer.ToArray()));

                const string responseBody = """{"id":"local-ok","choices":[],"usage":{"completion_tokens":2}}""";
                var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(responseBody)}\r\nConnection: close\r\n\r\n{responseBody}";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
            }
            catch (Exception ex)
            {
                capturedRequest.TrySetException(ex);
            }
        });

        var request = MakeRequest("llama-3-8b");
        request.ForwardedHeaders = new Dictionary<string, string>
        {
            ["Connection"] = "Upgrade, HTTP2-Settings, X-Connection-Scoped",
            ["Upgrade"] = "h2c",
            ["HTTP2-Settings"] = "AAEAAEAAAAIAAAAAAAMAAAAAAAQBAAAAAAUAAEAAAAYABgAA",
            ["Transfer-Encoding"] = "chunked",
            ["Content-Length"] = "999",
            ["Authorization"] = "Bearer caller-secret",
            ["X-Connection-Scoped"] = "drop",
            ["X-Trace-Id"] = "trace-1"
        };

        var proxy = CreateProxy();
        var upstream = await proxy.InvokeAsync(request);
        Assert.Equal(200, upstream.StatusCode);

        var raw = await capturedRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain("Transfer-Encoding", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Connection: Upgrade", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\r\nUpgrade:", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HTTP2-Settings", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("X-Connection-Scoped", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Authorization:", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Trace-Id: trace-1", raw, StringComparison.OrdinalIgnoreCase);

        var expectedLength = Encoding.UTF8.GetByteCount(request.OriginalJson);
        Assert.Contains($"Content-Length: {expectedLength}", raw, StringComparison.OrdinalIgnoreCase);
        var headerEnd = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var sentBody = raw[(headerEnd + 4)..];
        Assert.Equal(request.OriginalJson, sentBody);
    }

    /// <summary>
    /// G1 fallback: when the host container lacks the registry label, the proxy must
    /// match by the registered container's image/display-name (docker ps container name).
    /// </summary>
    [Fact]
    public async Task InvokeAsync_HostRegisteredContainer_NoLabel_FallsBackToImageName()
    {
        await SeedHostRegisteredContainer(image: "vllm-serve", displayName: "vllm-serve");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // No RegisteredRuntimeId — label missing (e.g. pre-registration container).
        _host.ListedContainers =
        [
            new ContainerInfo
            {
                Id = "host-c9",
                ModelId = "vllm-serve",
                ModelName = "vllm-serve",
                Status = ContainerStatus.Running,
                Port = port
            }
        ];

        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buf = new byte[4096];
            _ = await stream.ReadAsync(buf.AsMemory(0, buf.Length));
            var body = """{"id":"host-ok2","choices":[],"usage":{"completion_tokens":5}}""";
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {System.Text.Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
            var bytes = System.Text.Encoding.UTF8.GetBytes(response);
            await stream.WriteAsync(bytes);
        });

        var proxy = CreateProxy();
        var response = await proxy.InvokeAsync(MakeRequest("llama-3-8b"));

        Assert.Equal(200, response.StatusCode);
        Assert.Contains(port, _healthChecker.CheckedPorts);
    }
}
