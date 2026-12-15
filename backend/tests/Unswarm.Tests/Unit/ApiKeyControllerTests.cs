using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Unswarm.Api.Controllers;
using Unswarm.Api.Dtos;
using Unswarm.Core.Contracts;
using Unswarm.Core.Models;

namespace Unswarm.Tests.Unit;

public sealed class ApiKeyControllerTests
{
    private static IApiKeyStore NewStore() => TestApiKeyStore.Create();

    /// <summary>
    /// Controller with an Admin cookie principal installed. Inference/Agent key
    /// lifecycle now requires Admin, so tests that exercise those paths use this.
    /// </summary>
    private static ApiKeyController CreateController(IApiKeyStore? store = null, ICloudProviderStore? cloudProviders = null)
    {
        var controller = new ApiKeyController(
            store ?? NewStore(), cloudProviders ?? new StubCloudProviderStore(), new StubContainerRegistry(), new StubRouterProfileStore(),
            new LoggerFactory().CreateLogger<ApiKeyController>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Role, "Admin")], "TestAuth"))
            }
        };
        return controller;
    }

    /// <summary>Minimal ICloudProviderStore for controller tests: one configured provider.</summary>
    private sealed class StubCloudProviderStore : ICloudProviderStore
    {
        public List<string> ModelIds { get; } = [];
        public Task CreateAsync(string name, string baseUrl, string apiKeyPlaintext, string apiKeyHint, CancellationToken ct = default) => Task.CompletedTask;
        public Task CreateAsync(string name, string baseUrl, string? apiKeyPlaintext, string apiKeyHint, int authType, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateAsync(string id, string baseUrl, string? apiKeyPlaintext, string? apiKeyHint, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<CloudProviderListItem>> ListAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CloudProviderListItem>>([
                new CloudProviderListItem { Id = "cp-1", Name = "openai" }
            ]);
        public Task<CloudProviderReadItem?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<CloudProviderReadItem?>(null);
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
        public Task<string?> GetApiKeyAsync(string id, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SaveModelsAsync(string id, IReadOnlyList<string> modelIds, CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudProviderReadItem?> GetByNameAsync(string name, CancellationToken ct = default) => Task.FromResult<CloudProviderReadItem?>(null);
        public Task<bool> NameExistsAsync(string name, CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> GetModelIdsAsync(string id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(ModelIds);
        public Task SaveModelsAsync(string id, IReadOnlyList<CloudProviderModelMeta> models, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<CloudProviderModelMeta>> GetModelMetasAsync(string id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CloudProviderModelMeta>>([]);
        public Task SaveOAuthTokensAsync(string id, string accessTokenCiphertext, string refreshTokenCiphertext, DateTimeOffset? expiresAt, string? chatgptAccountId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<OAuthTokenSet?> GetOAuthTokensAsync(string id, CancellationToken ct = default) => Task.FromResult<OAuthTokenSet?>(null);
        public Task<int> GetAuthTypeAsync(string id, CancellationToken ct = default) => Task.FromResult(0);
    }

    /// <summary>Minimal IContainerRegistry for controller tests: no runtimes.</summary>
    private sealed class StubContainerRegistry : IContainerRegistry
    {
        public Task<IReadOnlyList<RegisteredRuntime>> ListAllAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RegisteredRuntime>>([]);
        public Task<RegisteredRuntime?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<RegisteredRuntime?>(null);
        public Task<RegisteredRuntime> CreateAsync(RegisteredRuntime container, CancellationToken ct = default) => Task.FromResult(container);
        public Task<RegisteredRuntime> UpdateAsync(string id, RegisteredRuntime container, CancellationToken ct = default) => Task.FromResult(container);
        public Task DeleteAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddModelMappingAsync(string registeredContainerId, string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveModelMappingAsync(string registeredContainerId, string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetModelIdsForContainerAsync(string registeredContainerId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> GetContainerIdForModelAsync(string modelName, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> GetAllContainerIdsForModelAsync(string modelName) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<(RegisteredRuntime A, RegisteredRuntime B)?> UpdateConcurrencyPairAsync(string idA, IReadOnlyList<string> newCanRunAlongWithA, string idB, IReadOnlyList<string> newCanRunAlongWithB, CancellationToken ct = default) => Task.FromResult<(RegisteredRuntime A, RegisteredRuntime B)?>(null);
    }

    /// <summary>Minimal IRouterProfileStore for controller tests: no profiles.</summary>
    private sealed class StubRouterProfileStore : IRouterProfileStore
    {
        public Task<IReadOnlyList<RouterProfile>> ListAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RouterProfile>>([]);
        public Task<RouterProfile?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<RouterProfile?>(null);
        public Task<RouterProfile?> GetByNameAsync(string name, CancellationToken ct = default) => Task.FromResult<RouterProfile?>(null);
        public Task<RouterProfile> CreateAsync(RouterProfile profile, CancellationToken ct = default) => Task.FromResult(profile);
        public Task<RouterProfile> UpdateAsync(string id, RouterProfile profile, CancellationToken ct = default) => Task.FromResult(profile);
        public Task SetActiveModelIdAsync(string id, string? activeModelId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<RouterProfile> SetThinkingEffortAsync(string id, string modelId, string? thinkingEffortOverride, CancellationToken ct = default) => Task.FromResult(new RouterProfile { Id = id, Name = "", Mode = RouterProfileMode.Auto, Entries = [], CreatedAt = default, UpdatedAt = default });
        public Task DeleteAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // ── Inference create ──────────────────────────────────────────────

    [Fact]
    public async Task Create_InferenceKey_ReturnsSecretWithUskPrefixAndScopeInference()
    {
        var ctrl = CreateController();
        var result = await ctrl.Create(new CreateApiKeyRequest("ci key"), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var resp = Assert.IsType<ApiKeyCreateResponse>(ok.Value);

        Assert.StartsWith("usk_", resp.Secret);
        Assert.Equal(ApiKeyScope.Inference, resp.Scope);
        Assert.Equal("ci key", resp.Name);
        Assert.True(resp.IsActive);
    }

    // ── Agent create ──────────────────────────────────────────────────

    [Fact]
    public async Task CreateAgent_AgentKey_ReturnsScopeAgent()
    {
        var ctrl = CreateController();
        var result = await ctrl.CreateAgent(new CreateApiKeyRequest("agent-prod"), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var resp = Assert.IsType<ApiKeyCreateResponse>(ok.Value);

        Assert.Equal("agent-prod", resp.Name);
        Assert.Equal(ApiKeyScope.Agent, resp.Scope);
        Assert.StartsWith("ak_", resp.Secret);
        Assert.True(resp.IsActive);
    }

    // ── Name validation ───────────────────────────────────────────────

    [Fact]
    public async Task Create_BlankName_ReturnsBadRequest()
    {
        var ctrl = CreateController();
        var result = await ctrl.Create(new CreateApiKeyRequest("  "), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task CreateAgent_BlankName_ReturnsBadRequest()
    {
        var ctrl = CreateController();
        var result = await ctrl.CreateAgent(new CreateApiKeyRequest("  "), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    // ── Agent key binding (boundAgentName) ────────────────────────────

    [Fact]
    public async Task CreateAgent_WithBoundAgentName_ReturnsAndPersistsBinding()
    {
        var store = NewStore();
        var ctrl = CreateController(store);

        var result = await ctrl.CreateAgent(
            new CreateApiKeyRequest("alpha key", BoundAgentName: "alpha"), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var resp = Assert.IsType<ApiKeyCreateResponse>(ok.Value);
        Assert.Equal("alpha", resp.BoundAgentName);

        // Binding persisted; the secret authenticates to the bound entity.
        var entity = await store.AuthenticateAsync(resp.Secret);
        Assert.NotNull(entity);
        Assert.Equal("alpha", entity!.BoundAgentName);
    }

    [Fact]
    public async Task CreateAgent_WithoutBoundAgentName_StaysUnbound()
    {
        var ctrl = CreateController();
        var result = await ctrl.CreateAgent(new CreateApiKeyRequest("free"), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var resp = Assert.IsType<ApiKeyCreateResponse>(ok.Value);
        Assert.Null(resp.BoundAgentName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateAgent_BlankBoundAgentName_ReturnsBadRequest(string boundAgentName)
    {
        var ctrl = CreateController();
        var result = await ctrl.CreateAgent(
            new CreateApiKeyRequest("bad", BoundAgentName: boundAgentName), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task List_IncludesBoundAgentName()
    {
        var store = NewStore();
        var ctrl = CreateController(store);

        await ctrl.Create(new CreateApiKeyRequest("inf-key"), CancellationToken.None);
        await ctrl.CreateAgent(new CreateApiKeyRequest("ag-key", BoundAgentName: "alpha"), CancellationToken.None);

        var result = await ctrl.List(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var items = Assert.IsAssignableFrom<IEnumerable<ApiKeyListItem>>(ok.Value).ToList();

        Assert.Null(items.Single(i => i.Name == "inf-key").BoundAgentName);
        Assert.Equal("alpha", items.Single(i => i.Name == "ag-key").BoundAgentName);
    }

    // ── Stored-hash authenticates ─────────────────────────────────────

    [Fact]
    public async Task Create_ThenAuthenticateAsync_SecretIsValidated()
    {
        var store = NewStore();
        var ctrl = CreateController(store);

        var result = await ctrl.Create(new CreateApiKeyRequest("auth-test"), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var resp = Assert.IsType<ApiKeyCreateResponse>(ok.Value);

        // The raw secret must authenticate against the real store's stored hash.
        var entity = await store.AuthenticateAsync(resp.Secret);
        Assert.NotNull(entity);
        Assert.Equal(resp.Id, entity!.Id);
        Assert.Equal("auth-test", entity.Name);
        Assert.Equal(ApiKeyScope.Inference, entity.Scope);
    }

    // ── JSON serialization (lowercase scope) ──────────────────────────

    [Fact]
    public async Task CreateAgent_ResponseJson_ContainsLowercaseScopeAgent()
    {
        var ctrl = CreateController();
        var result = await ctrl.CreateAgent(new CreateApiKeyRequest("json-test"), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var resp = Assert.IsType<ApiKeyCreateResponse>(ok.Value);

        // Serialize through the property-level converter on the DTO.
        var json = JsonSerializer.Serialize(resp, JsonOptions);

        Assert.Contains("\"scope\":\"agent\"", json);
        Assert.DoesNotContain("\"scope\":\"Agent\"", json);
    }

    // ── List returns both scopes ──────────────────────────────────────

    [Fact]
    public async Task List_ReturnsBothScopes()
    {
        var store = NewStore();
        var ctrl = CreateController(store);

        await ctrl.Create(new CreateApiKeyRequest("inf-key"), CancellationToken.None);
        await ctrl.CreateAgent(new CreateApiKeyRequest("ag-key"), CancellationToken.None);

        var result = await ctrl.List(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var items = Assert.IsAssignableFrom<IEnumerable<ApiKeyListItem>>(ok.Value).ToList();

        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.Scope == ApiKeyScope.Inference && i.Name == "inf-key");
        Assert.Contains(items, i => i.Scope == ApiKeyScope.Agent && i.Name == "ag-key");
    }

    // ── Revoke ────────────────────────────────────────────────────────

    [Fact]
    public async Task Revoke_ExistingKey_ReturnsNoContentAndDeactivates()
    {
        var store = NewStore();
        var ctrl = CreateController(store);

        var created = await store.CreateAsync("to-revoke", ApiKeyScope.Inference);

        var result = await ctrl.Revoke(created.Id, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        var item = await store.GetAsync(created.Id);
        Assert.NotNull(item);
        Assert.False(item!.IsActive);
    }

    // ── Rotate reveals new secret ─────────────────────────────────────

    [Fact]
    public async Task Rotate_ExistingKey_RevealsNewSecret()
    {
        var store = NewStore();
        var ctrl = CreateController(store);

        var created = await store.CreateAsync("rotatable", ApiKeyScope.Agent);

        var result = await ctrl.Rotate(created.Id, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var resp = Assert.IsType<ApiKeyCreateResponse>(ok.Value);

        Assert.Equal(created.Id, resp.Id);
        Assert.Equal("rotatable", resp.Name);
        Assert.Equal(ApiKeyScope.Agent, resp.Scope);
        Assert.StartsWith("ak_", resp.Secret);
        Assert.NotEqual(created.Secret, resp.Secret);
    }

    // ── Unknown id → 404 ─────────────────────────────────────────────

    [Fact]
    public async Task Rotate_UnknownId_ReturnsNotFound()
    {
        var ctrl = CreateController();

        var result = await ctrl.Rotate("nonexistent", CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // ── Get ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Get_ExistingKey_ReturnsOk()
    {
        var store = NewStore();
        var created = await store.CreateAsync("lookup", ApiKeyScope.Inference);
        var ctrl = CreateController(store);

        var result = await ctrl.Get(created.Id, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var item = Assert.IsType<ApiKeyListItem>(ok.Value);
        Assert.Equal(created.Id, item.Id);
        Assert.Equal("lookup", item.Name);
    }

    [Fact]
    public async Task Get_UnknownKey_ReturnsNotFound()
    {
        var ctrl = CreateController();

        var result = await ctrl.Get("nonexistent", CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    // ── GetAccess ─────────────────────────────────────────────────────

    [Fact]
    public async Task GetAccess_ExistingInferenceKey_ReturnsStoredAccess()
    {
        var store = NewStore();
        var created = await store.CreateAsync("scoped", ApiKeyScope.Inference);
        await store.SaveAccessAsync(created.Id, new KeyAccess { Providers = ["openai"], Models = ["gpt-4o"] });
        var ctrl = CreateController(store);

        var result = await ctrl.GetAccess(created.Id, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<KeyAccessDto>(ok.Value);
        Assert.Contains("openai", dto.Providers);
        Assert.Contains("gpt-4o", dto.Models);
    }

    [Fact]
    public async Task GetAccess_UnknownKey_ReturnsNotFound()
    {
        var ctrl = CreateController();

        var result = await ctrl.GetAccess("nonexistent", CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetAccess_AgentKey_ReturnsBadRequest()
    {
        var store = NewStore();
        var created = await store.CreateAsync("agent-access", ApiKeyScope.Agent);
        var ctrl = CreateController(store);

        var result = await ctrl.GetAccess(created.Id, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    // ── SaveAccess ────────────────────────────────────────────────────

    [Fact]
    public async Task SaveAccess_KnownProviderAndModel_SavesAndReturns()
    {
        var store = NewStore();
        var created = await store.CreateAsync("scoped", ApiKeyScope.Inference);
        var ctrl = CreateController(store);

        var result = await ctrl.SaveAccess(created.Id,
            new KeyAccessDto { Providers = ["openai"], Models = ["gpt-4o"] }, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<KeyAccessDto>(ok.Value);
        Assert.Equal(["openai"], dto.Providers);
        Assert.Equal(["gpt-4o"], dto.Models);
    }

    [Fact]
    public async Task SaveAccess_BareCloudModelId_CanonicalizedToFullCloudId()
    {
        var store = NewStore();
        var created = await store.CreateAsync("scoped", ApiKeyScope.Inference);
        var cloudProviders = new StubCloudProviderStore();
        cloudProviders.ModelIds.Add("gpt-4o");
        var ctrl = CreateController(store, cloudProviders);

        var result = await ctrl.SaveAccess(created.Id,
            new KeyAccessDto { Providers = [], Models = ["gpt-4o"] }, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<KeyAccessDto>(ok.Value);
        Assert.Equal(["cloud/openai/gpt-4o"], dto.Models);
    }

    [Fact]
    public async Task SaveAccess_UnknownProvider_IsStripped()
    {
        var store = NewStore();
        var created = await store.CreateAsync("scoped", ApiKeyScope.Inference);
        var ctrl = CreateController(store);

        var result = await ctrl.SaveAccess(created.Id,
            new KeyAccessDto { Providers = ["openai", "ghost-provider"], Models = [] }, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<KeyAccessDto>(ok.Value);
        Assert.Equal(["openai"], dto.Providers);
    }

    [Fact]
    public async Task SaveAccess_AgentKey_ReturnsBadRequest()
    {
        var store = NewStore();
        var created = await store.CreateAsync("agent-access", ApiKeyScope.Agent);
        var ctrl = CreateController(store);

        var result = await ctrl.SaveAccess(created.Id,
            new KeyAccessDto { Providers = ["openai"] }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task SaveAccess_UnknownKey_ReturnsNotFound()
    {
        var ctrl = CreateController();

        var result = await ctrl.SaveAccess("nonexistent",
            new KeyAccessDto { Providers = ["openai"] }, CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task SaveAccess_TooManyModels_ReturnsBadRequest()
    {
        var store = NewStore();
        var created = await store.CreateAsync("scoped", ApiKeyScope.Inference);
        var ctrl = CreateController(store);
        var models = Enumerable.Range(0, 501).Select(i => $"model-{i}").ToList();

        var result = await ctrl.SaveAccess(created.Id,
            new KeyAccessDto { Providers = [], Models = models }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    // ── Self-target guard (revoke/rotate own key) ─────────────────────

    [Fact]
    public async Task Revoke_OwnKey_Forbids()
    {
        var store = NewStore();
        var created = await store.CreateAsync("self", ApiKeyScope.ControlPlane);
        var ctrl = CreateController(store);
        SetCallerKeyId(ctrl, created.Id);

        var result = await ctrl.Revoke(created.Id, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task Rotate_OwnKey_Forbids()
    {
        var store = NewStore();
        var created = await store.CreateAsync("self", ApiKeyScope.ControlPlane);
        var ctrl = CreateController(store);
        SetCallerKeyId(ctrl, created.Id);

        var result = await ctrl.Rotate(created.Id, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
    }

    private static void SetCallerKeyId(ApiKeyController controller, string keyId)
    {
        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "Admin"), new Claim("unswarm:key-id", keyId)], "TestAuth"));
    }
}
