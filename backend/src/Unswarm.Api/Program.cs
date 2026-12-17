using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Unswarm.Api.Configuration;
using Unswarm.Api.Middleware;
using Unswarm.Api.BackgroundServices;
using Unswarm.Api.Services;
using Unswarm.Core.Contracts;
using Unswarm.Core.Models;
using Unswarm.Core.Persistence;
using Unswarm.Core.Services;
using Unswarm.Core.Services.Scheduler;
using Unswarm.Core.Services.Validation;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Unswarm.Core.Telemetry;

// ── CLI args ───────────────────────────────────────────────────────────────
string? adminSetupPassword = null;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--admin-setup")
    {
        adminSetupPassword = args[i + 1];
        // Passing secrets via argv leaks them to `ps` and shell history —
        // prefer the UNSWARM_ADMIN_PASSWORD environment variable.
        Console.WriteLine("Warning: --admin-setup passes the admin password via argv, which is visible in process listings and shell history. Prefer the UNSWARM_ADMIN_PASSWORD environment variable instead.");
        break;
    }
}

// Environment-variable alternative to --admin-setup (argv wins if both set).
adminSetupPassword ??= Environment.GetEnvironmentVariable("UNSWARM_ADMIN_PASSWORD") is { Length: > 0 } envPassword
    ? envPassword
    : null;

var builder = WebApplication.CreateBuilder(args);

// ── Database ──────────────────────────────────────────────────────────────
var dbPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    ".config", "unswarm", "unswarm.db");
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
var connectionString = $"Data Source={dbPath}";

// Shared app data directory (~/.config/unswarm; /data/.config/unswarm in the
// container, where HOME is pointed at the mounted volume). The DataProtection
// key ring lives here too so persisted API-key ciphertexts survive restarts.
var appDataDir = Path.GetDirectoryName(dbPath)!;
builder.Services.AddDbContext<UnswarmDbContext>(options =>
    options.UseSqlite(connectionString)
           .AddInterceptors(SqliteTuningInterceptor.Instance));

// Factory for services that manage their own DbContext lifetime (singleton services)
builder.Services.AddSingleton<Func<UnswarmDbContext>>(sp =>
{
    return () =>
    {
        var optionsBuilder = new DbContextOptionsBuilder<UnswarmDbContext>();
        optionsBuilder.UseSqlite(connectionString)
                      .AddInterceptors(SqliteTuningInterceptor.Instance);
        return new UnswarmDbContext(optionsBuilder.Options);
    };
});

// ── Data Protection ───────────────────────────────────────────────────────
// Persist the key ring under the app data dir (<datadir>/keys). Without this,
// keys are regenerated on every restart and previously encrypted API-key
// ciphertexts (CloudProviderStore, ApiKeyStore) become undecryptable. In the
// container HOME=/data and the unswarm-data volume keeps <datadir>/keys across
// container recreation.
var dataProtectionKeyDir = Path.Combine(appDataDir, "keys");
Directory.CreateDirectory(dataProtectionKeyDir);
builder.Services.AddDataProtection()
    // Stable application discriminator: without this it derives from the
    // content-root path, so host runs and container runs would each reject
    // the other's ciphertexts even when sharing the same key directory.
    .SetApplicationName("unswarm")
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeyDir));

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ControlPlanePermissionFilter>();

// ── Identity + Auth ────────────────────────────────────────────────────────
builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        // Password settings (relaxed for self-hosted, but with a sane minimum)
        options.Password.RequireDigit = false;
        options.Password.RequireLowercase = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequiredLength = 10;
        options.Password.RequiredUniqueChars = 1;

        // Lockout settings
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.AllowedForNewUsers = true;

        // User settings
        options.User.RequireUniqueEmail = false;
        options.SignIn.RequireConfirmedEmail = false;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<UnswarmDbContext>()
    .AddDefaultTokenProviders();

builder.Services.AddScoped<SignInManager<ApplicationUser>>();

// Register the authentication scheme so SignInAsync has a handler to call
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddCookie(IdentityConstants.ApplicationScheme);

// Cookie authentication for SPA. The auth cookie's Secure policy comes from
// Auth:CookieSecurePolicy (env Auth__CookieSecurePolicy): "Always"/"https"
// by default (fail-closed; browsers only send it over HTTPS/loopback), or
// "SameAsRequest"/"http" to opt in to plain-HTTP serving on a trusted
// LAN/VPN address. Resolved eagerly so an invalid value fails at startup.
var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
var cookieSecurePolicy = authOptions.ResolveCookieSecurePolicy();
if (cookieSecurePolicy != CookieSecurePolicy.Always)
{
    Console.WriteLine(
        $"Warning: Auth:CookieSecurePolicy={authOptions.CookieSecurePolicy} — the auth cookie will not be Secure " +
        "on HTTP requests. Only use this on a trusted network; prefer HTTPS (Auth__CookieSecurePolicy=Always).");
}
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = ".Unswarm.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = cookieSecurePolicy;
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;

    // For SPA: return 401/403 instead of redirecting to login
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});

// Container host address for reaching model containers (127.0.0.1 bare metal, host.docker.internal in Docker).
builder.Services.Configure<ContainerHostOptions>(builder.Configuration.GetSection(ContainerHostOptions.SectionName));

// Host scripts directory for runtime launcher scripts (.sh).
// Default: ~/.config/unswarm/scripts/ (bare metal) or /data/scripts (Docker bind mount).
builder.Services.Configure<HostScriptsOptions>(builder.Configuration.GetSection(HostScriptsOptions.SectionName));

// Auth options (ProtectedPaths for path-scoped API key protection)
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));

// Role-free global container-create denylist options (Docker section).
builder.Services.Configure<DockerPolicyOptions>(builder.Configuration.GetSection(DockerPolicyOptions.SectionName));

// ── Core services ─────────────────────────────────────────────────────────
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ILogStore, LogStore>();
builder.Services.AddSingleton<IStatsTracker, StatsTracker>();
builder.Services.AddSingleton<IDockerController, DockerController>();
builder.Services.AddSingleton<IHealthChecker, HealthChecker>();
builder.Services.AddSingleton<IInferenceProxy, InferenceProxy>();
builder.Services.AddSingleton<ModelDiscoveryService>();
builder.Services.AddScoped<IModelRegistry, ModelRegistry>();
        // Singleton: SettingsStore is stateless (Func<UnswarmDbContext> holder, fresh
        // DbContext per call) and is consumed by singletons (SchedulerWorker, global
        // channel factory). Scoped registration would fail DI scope validation.
        builder.Services.AddSingleton<ISettingsStore, SettingsStore>();
builder.Services.AddScoped<ModelValidator>();
builder.Services.AddScoped<IBenchmarkHistory, BenchmarkHistoryService>();
builder.Services.AddScoped<IPromptStore, PromptStore>();
builder.Services.AddSingleton<IApiKeyStore, ApiKeyStore>();
builder.Services.AddSingleton<IContainerRegistry, ContainerRegistry>();
builder.Services.AddSingleton<HostScriptRuntimeController>();
builder.Services.AddSingleton<HostScriptDirectoryService>();
builder.Services.AddScoped<IContainerRegistrationService, ContainerRegistrationService>();
builder.Services.AddScoped<IContainerCreationService, ContainerCreationService>();
builder.Services.AddSingleton<IAgentRegistry, AgentRegistry>();
builder.Services.AddSingleton<IDockerControllerRouter, DockerControllerRouter>();
builder.Services.AddSingleton<IModelTargetResolver, ModelTargetResolver>();
builder.Services.AddScoped<IUsageRecorder, UsageRecorder>();
// Per-key model access control for the /v1 inference surface. Shares the API key
// store so access rules are served from its hot-path cache (invalidated on save).
builder.Services.AddScoped<IApiKeyAccessService>(sp => new ApiKeyAccessService(
    sp.GetRequiredService<Func<UnswarmDbContext>>(),
    sp.GetRequiredService<IContainerRegistry>(),
    sp.GetRequiredService<ILogger<ApiKeyAccessService>>(),
    sp.GetRequiredService<IApiKeyStore>()));
// Singleton: usage records are fanned out to /ws/metrics live-tail subscribers
// from UsageRecorder's throwaway scopes.
builder.Services.AddSingleton<IUsageLiveTailBroadcaster, UsageLiveTailBroadcaster>();
builder.Services.AddSingleton<IRuntimeStatusBroadcaster, RuntimeStatusBroadcaster>();

// Cloud providers: scoped store (Func<UnswarmDbContext> holder, like other scoped stores)
builder.Services.AddSingleton<IApiKeyEncryptor, DataProtectionEncryptor>();
builder.Services.AddScoped<ICloudProviderStore, CloudProviderStore>();

// Cloud forwarding: singleton (global SemaphoreSlim concurrency cap) with
// IServiceScopeFactory to resolve scoped ICloudProviderStore per request.
builder.Services.AddSingleton<ICloudForwardingService, CloudForwardingService>();

// ChatGPT subscription forwarding: singleton (global SemaphoreSlim concurrency cap)
// Translates chat/completions → Responses API and SSE back to chat/completions.
builder.Services.AddSingleton<IChatGPTSubscriptionForwardingService, ChatGPTSubscriptionForwardingService>();

// ChatGPT OAuth device code flow
builder.Services.AddHttpClient("chatgpt-oauth");
builder.Services.AddSingleton<IChatGptOAuthService, ChatGptOAuthService>();

// Router profiles: CRUD store following the same scoped pattern as CloudProviderStore
builder.Services.AddSingleton<IRouterProfileStore, RouterProfileStore>();
builder.Services.AddSingleton<IRouterProfileService, RouterProfileService>();
builder.Services.AddSingleton<RouterProfileActivityTracker>();
builder.Services.AddSingleton<RouterProfileHandler>();

// ── HTTP Client for cloud providers ──────────────────────────────────────
// Dedicated named client with infinite timeout for long-running upstream streams.
// Cancellation is driven by the request's CancellationToken so client disconnect
// cancels the upstream call (stops token spend).
//
// SSRF egress filter: private/reserved upstream addresses are denied inside the
// ConnectCallback (after DNS, before connect) unless the operator opts in via
// CloudProviders:AllowPrivateEgress or lists the host in
// CloudProviders:AllowedPrivateHosts (exact host or ".suffix", case-insensitive,
// port ignored). The filter runs per address so redirects/rebinding that
// reconnect are re-checked, and it fails closed when every address is blocked.
//
// ConnectCallback: prefer IPv4 when a host publishes both A and AAAA records.
// Some networks blackhole IPv6 (SYN sent, never answered); the default handler
// then hangs on the first AAAA forever because the overall client timeout is
// infinite — every cloud-proxied request stalls with no error surfaced. Trying
// addresses in IPv4-first order with a short per-address connect window falls
// through to a working family instead.
var allowPrivateEgress = builder.Configuration.GetValue<bool>("CloudProviders:AllowPrivateEgress");
var allowedPrivateHosts = builder.Configuration.GetSection("CloudProviders:AllowedPrivateHosts").Get<string[]>() ?? [];

builder.Services.AddHttpClient("cloud-provider")
    .ConfigureHttpClient(c =>
    {
        c.Timeout = Timeout.InfiniteTimeSpan;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(20),
        ConnectCallback = async (ctx, ct) =>
        {
            var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
            // Stable sort: IPv4 first when both families are present.
            var ordered = addrs
                .Select((a, i) => (Addr: a, Index: i))
                .OrderByDescending(x => x.Addr.AddressFamily == AddressFamily.InterNetwork)
                .ThenBy(x => x.Index)
                .Select(x => x.Addr)
                .ToArray();

            var hostExplicitlyAllowed = NetworkAddressPolicy.MatchesAllowedHost(ctx.DnsEndPoint.Host, allowedPrivateHosts);

            Exception? lastError = null;
            foreach (var addr in ordered)
            {
                if (!allowPrivateEgress
                    && !hostExplicitlyAllowed
                    && NetworkAddressPolicy.IsPrivateOrReserved(addr))
                {
                    lastError = new HttpRequestException(
                        $"Blocked private/reserved address {addr} for host {ctx.DnsEndPoint.Host}");
                    continue;
                }

                try
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await socket.ConnectAsync(addr, ctx.DnsEndPoint.Port, attemptCts.Token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastError = ex;
                }
            }

            throw new HttpRequestException(
                $"Failed to connect to {ctx.DnsEndPoint.Host}:{ctx.DnsEndPoint.Port}", lastError);
        },
    });

// ── Scheduler ─────────────────────────────────────────────────────────────
// Global bounded channel: depth loaded from settings at first resolution.
// Sync-over-async (GetAwaiter().GetResult()) is safe here because the
// DbContext factory uses an in-process SQLite database with no real I/O.
builder.Services.AddSingleton(sp =>
{
    var settingsStore = sp.GetRequiredService<ISettingsStore>();
    // Load settings synchronously at startup — safe for in-process SQLite.
    var settings = settingsStore.GetAsync().GetAwaiter().GetResult();
    var depth = Math.Clamp(settings.MaxQueueDepth, 1, 10000);
    return Channel.CreateBounded<InferenceRequest>(
        new BoundedChannelOptions(depth) { FullMode = BoundedChannelFullMode.Wait });
});
builder.Services.AddSingleton<SchedulerSettings>();
builder.Services.AddSingleton<SchedulerWorker>();
builder.Services.AddSingleton<ISchedulerQueue, SchedulerQueue>();
builder.Services.AddSingleton<ISchedulerDrainer>(sp => sp.GetRequiredService<SchedulerWorker>());

// ── OpenTelemetry ─────────────────────────────────────────────────────────
// Traces + metrics for ASP.NET Core and HttpClient, plus Unswarm's custom
// "Unswarm" meter. OTLP export is enabled only when OTEL_EXPORTER_OTLP_ENDPOINT
// is set; Prometheus scraping is always available at /internal/metrics. With no exporter
// configured everything stays in-process and cheap (no-op instruments).
var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(
        serviceName: builder.Environment.ApplicationName ?? "Unswarm.Api"))
    .WithTracing(tracing =>
    {
        tracing.AddAspNetCoreInstrumentation()
               .AddHttpClientInstrumentation();

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            tracing.AddOtlpExporter(options =>
            {
                options.Endpoint = new Uri(otlpEndpoint);
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
            });
        }
    });

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(
        serviceName: builder.Environment.ApplicationName ?? "Unswarm.Api"))
    .WithMetrics(metrics =>
    {
        metrics.AddAspNetCoreInstrumentation()
               .AddHttpClientInstrumentation()
               .AddMeter(UnswarmMetrics.MeterName)
               .AddPrometheusExporter();

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            metrics.AddOtlpExporter((options, metricReaderOptions) =>
            {
                options.Endpoint = new Uri(otlpEndpoint);
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
            });
        }
    });

// ── Controllers ───────────────────────────────────────────────────────────
builder.Services.AddControllers()
    .AddMvcOptions(options => options.Filters.AddService<ControlPlanePermissionFilter>())
    .AddJsonOptions(o =>
    {
        // Frontend wire contract for statuses is lowercase (AgentsController
        // ToContainerStatus precedent). CamelCase aligns all enum-typed DTO statuses
        // (ModelStatus, ContainerStatus, QueueItemStatus) with the frontend types.
        // JsonStringEnumConverter still READS case-insensitively, so request bodies
        // with either casing keep working.
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    });

// ── Authorization policies (path-scoped API keys) ─────────────────────
// An API key carries an "unswarm:key-scope" claim set by ApiKeyAuthMiddleware.
// The control plane is gated by the cookie principal + roles; inference and
// agent surfaces are gated by their scope so a key can never cross surfaces.
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Cookie", policy => policy.RequireAuthenticatedUser());
    options.AddPolicy("InferenceKey", policy =>
        policy.RequireClaim(ApiKeyAuthMiddleware.ScopeClaimType, ApiKeyScope.Inference.ToString()));
    options.AddPolicy("AgentKey", policy =>
        policy.RequireClaim(ApiKeyAuthMiddleware.ScopeClaimType, ApiKeyScope.Agent.ToString()));
    options.AddPolicy("ControlPlaneKey", policy =>
        policy.RequireClaim(ApiKeyAuthMiddleware.ScopeClaimType, ApiKeyScope.ControlPlane.ToString()));
    options.AddPolicy("ControlPlaneAccess", policy =>
        policy.RequireAuthenticatedUser().RequireAssertion(context =>
            context.User.IsInRole("Admin")
            || context.User.HasClaim(ApiKeyAuthMiddleware.ScopeClaimType, ApiKeyScope.ControlPlane.ToString())));
    // Admin-only surfaces. API-key principals carry no role claim
    // (ApiKeyAuthMiddleware.WithKeyIdentity), so they are always rejected.
    options.AddPolicy("AdminOnly", policy => policy.RequireAuthenticatedUser().RequireRole("Admin"));
});

// ── Background services ──────────────────────────────────────────────────
builder.Services.AddHostedService<SchedulerHostedService>();
// builder.Services.AddHostedService<HealthCheckService>();   // disabled: proxy handles container lifecycle on-demand
builder.Services.AddHostedService<IdleShutdownService>();
builder.Services.AddHostedService<LogRetentionService>();
builder.Services.AddHostedService<ContainerLogProbe>();
builder.Services.AddHostedService<StuckStateRecoveryService>();

// ── Global exception handling ─────────────────────────────────────────────
// Unhandled exceptions become RFC7807 ProblemDetails instead of an empty 500.
builder.Services.AddExceptionHandler(_ => { });
builder.Services.AddProblemDetails();

// ── Response compression (replaces nginx gzip) ───────────────────────────
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
});

// ── Health checks ─────────────────────────────────────────────────────────
builder.Services.AddHealthChecks();

// ── CORS ──────────────────────────────────────────────────────────────────
var corsAllowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:3000", "http://localhost:5173"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("SpaCors", policy =>
    {
        policy.WithOrigins(corsAllowedOrigins)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var path = context.Request.Path;

        // /v1 inference endpoints: higher limit, keyed by API key ID
        if (path.StartsWithSegments("/v1"))
        {
            var apiKeyId = context.User.FindFirst("unswarm:key-id")?.Value ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"apikey:{apiKeyId}",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 600,
                    QueueLimit = 0,
                    Window = TimeSpan.FromMinutes(1)
                });
        }

        // Everything that is not the management API is unlimited: SPA assets,
        // the index.html fallback, /health, Prometheus scraping and Swagger.
        // A single navigation can fan out to a dozen hashed chunks on top of a
        // steady stream of SPA polling; a 429 on a lazy-route chunk makes the
        // dynamic import reject, and React.lazy caches rejections for the rest
        // of the session (URL changes, page never renders until reload).
        if (!path.StartsWithSegments("/api"))
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }

        // Management endpoints: per-user when authenticated, per-IP otherwise.
        // An authenticated user browsing the dashboard should never trip the same
        // shared-IP bucket as unauthenticated callers. Headroom above the SPA's
        // own polling cadence (queue snapshot: every 2s) plus page-load bursts.
        var mgmtKey = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value is { Length: > 0 } uid
            ? $"user:{uid}"
            : $"ip:{context.Connection.RemoteIpAddress}";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: mgmtKey,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                QueueLimit = 0,
                Window = TimeSpan.FromMinutes(1)
            });
    });
});

// ── Swagger / OpenAPI ──────────────────────────────────────────────────────
// Auto-generated OpenAPI 3.0 spec + Swagger UI from controllers and DTOs.
// Available at /swagger (UI) and /swagger/v1/swagger.json (spec).
// Exposed in all environments so self-hosted deployments get docs out of the box.
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "Unswarm API",
        Version = "1.0",
        Description = "Self-hosted control plane for managing LLM inference infrastructure. " +
            "The /v1 surface is an OpenAI-compatible proxy; /api/* is the management REST API."
    });

    // Include the XML documentation file so method/parameter descriptions appear in Swagger.
    var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
        options.IncludeXmlComments(xmlPath);

    // API key security scheme (Bearer token used by /v1 and /api/*).
    options.AddSecurityDefinition("ApiKey", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
        Description = "API key authentication. Prefix with 'Bearer ': Authorization: Bearer <key>"
    });

    options.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "ApiKey" }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// ── HSTS (non-development only) ──────────────────────────────────────────
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

// ── Initialize database ──────────────────────────────────────────────────
// EF Core migrations: applies pending migrations (creating __EFMigrationsHistory
// and the full schema on a fresh DB). Replaces the old EnsureCreated + PRAGMA
// drift-repair approach; pre-release, old dev DB files are simply disposable.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<UnswarmDbContext>();
    await db.Database.MigrateAsync();
}

// ── Seed roles and admin user ──────────────────────────────────────────
await SeedRolesAsync(app.Services);
await SeedAdminUserAsync(app.Services, adminSetupPassword);

// ── Adopt orphaned script processes ─────────────────────────────────────
// If the server restarts while host script runtimes are alive, their PID files
// survive on disk. Adopt them so IdleShutdown and StopScript can manage them.
await app.Services.GetRequiredService<HostScriptRuntimeController>()
    .AdoptOrphanedScriptsAsync();

// ── Middleware ────────────────────────────────────────────────────────────
app.UseResponseCompression();

// Early: unhandled exceptions anywhere in the pipeline become RFC7807
// ProblemDetails instead of an empty 500.
app.UseExceptionHandler();

app.UseCors("SpaCors");
app.UseAuthentication();
app.UseMiddleware<ApiKeyAuthMiddleware>();
app.UseAuthorization();
app.UseRateLimiter();
var wsOptions = new WebSocketOptions();
foreach (var origin in corsAllowedOrigins)
    wsOptions.AllowedOrigins.Add(origin);
app.UseWebSockets(wsOptions);
app.UseMiddleware<SecurityHeadersMiddleware>();

// ── SPA static files ───────────────────────────────────────────────────
// Serve the React build output from wwwroot/. UseDefaultFiles serves
// index.html for directory requests; UseStaticFiles serves CSS/JS/images.
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // Immutable cache for hashed assets (e.g. /assets/index-CI0GKdDi.js)
        var path = ctx.Context.Request.Path.Value ?? "";
        if (path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "public, max-age=2592000, immutable";
        }
    }
});

// ── Swagger ────────────────────────────────────────────────────────────────
// Serves the auto-generated OpenAPI spec JSON.
app.UseSwagger();

// Swagger UI — interactive API docs. Anonymous so unauthenticated users can explore.
app.UseSwaggerUI(options => {
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "Unswarm API v1");
});

// ── Prometheus /internal/metrics scrape protection ────────────────────────
// Lives under /internal/ so it can never shadow the SPA's /metrics page.
// The endpoint itself stays AllowAnonymous (scrapers can't do the cookie
// dance); this guard decides who may read it:
//   - Prometheus:ScrapeToken set (env PROMETHEUS_SCRAPE_TOKEN): require
//     "Authorization: Bearer <token>", 401 otherwise.
//   - Unset: loopback-only (127.0.0.1 / ::1), 403 for everyone else.
app.Use(async (context, next) =>
{
    if (context.Request.Path.Value?.Equals("/internal/metrics", StringComparison.OrdinalIgnoreCase) == true)
    {
        var scrapeToken = Environment.GetEnvironmentVariable("PROMETHEUS_SCRAPE_TOKEN");
        if (string.IsNullOrWhiteSpace(scrapeToken))
            scrapeToken = context.RequestServices.GetRequiredService<IConfiguration>()["Prometheus:ScrapeToken"];

        if (!string.IsNullOrWhiteSpace(scrapeToken))
        {
            var presented = context.Request.Headers.Authorization.ToString();
            var presentedToken = presented.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? presented["Bearer ".Length..].Trim()
                : string.Empty;
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(presentedToken),
                    System.Text.Encoding.UTF8.GetBytes(scrapeToken)))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }
        else
        {
            var remote = context.Connection.RemoteIpAddress;
            var isLoopback = remote is not null && IPAddress.IsLoopback(remote); // covers 127.0.0.1 and ::1
            if (!isLoopback)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
    }

    await next(context);
});
app.MapControllers();

// Anonymous liveness probe — deliberately outside any auth surface
// ("/health" is not a protected prefix in ApiKeyAuthMiddleware).
app.MapHealthChecks("/health");

// Prometheus scrape endpoint — access is gated by the scrape-protection
// middleware above ("/internal/metrics" is not a protected prefix in
// ApiKeyAuthMiddleware). Serves whatever the OpenTelemetry metric provider has
// collected, including the "Unswarm" meter. Deliberately NOT "/metrics" so the
// SPA's client-side /metrics route still reaches MapFallbackToFile below.
app.MapPrometheusScrapingEndpoint("/internal/metrics").AllowAnonymous();

// ── SPA fallback ────────────────────────────────────────────────────────
// Any request that doesn't match a controller, health check, metrics,
// or Swagger endpoint falls through to index.html for client-side routing.
app.MapFallbackToFile("index.html");

app.Run();

static async Task SeedRolesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

    string[] roles = ["Admin", "User"];
    foreach (var role in roles)
    {
        if (!await roleManager.RoleExistsAsync(role))
        {
            await roleManager.CreateAsync(new IdentityRole(role));
        }
    }
}

static async Task SeedAdminUserAsync(IServiceProvider services, string? adminSetupPassword)
{
    using var scope = services.CreateScope();
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

    var existingAdmin = await userManager.FindByNameAsync("admin");

    // No --admin-setup flag: skip (print instructions if no admin exists)
    if (string.IsNullOrWhiteSpace(adminSetupPassword))
    {
        if (existingAdmin == null)
        {
            Console.WriteLine("No admin user exists. Run with --admin-setup <password> to create one:");
            Console.WriteLine("  unswarm --admin-setup 'your-password'");
        }
        return;
    }

    // Admin exists — reset their password
    if (existingAdmin != null)
    {
        var token = await userManager.GeneratePasswordResetTokenAsync(existingAdmin);
        var result = await userManager.ResetPasswordAsync(existingAdmin, token, adminSetupPassword);
        if (result.Succeeded)
        {
            existingAdmin.IsTempPassword = true;
            await userManager.UpdateAsync(existingAdmin);
            Console.WriteLine("Admin password has been reset.");
        }
        else
        {
            Console.Error.WriteLine($"Failed to reset admin password: {string.Join(", ", result.Errors.Select(e => e.Description))}");
        }
        return;
    }

    // First run — create admin user
    var admin = new ApplicationUser
    {
        UserName = "admin",
        IsTempPassword = true
    };

    var createResult = await userManager.CreateAsync(admin, adminSetupPassword);
    if (createResult.Succeeded)
    {
        await userManager.AddToRoleAsync(admin, "Admin");
        Console.WriteLine("Created admin user (username: admin). Change the password immediately.");
    }
    else
    {
        Console.Error.WriteLine($"Failed to create admin user: {string.Join(", ", createResult.Errors.Select(e => e.Description))}");
    }
}

/// <summary>
/// Adds security headers: Content-Security-Policy, X-Content-Type-Options,
/// X-Frame-Options, Referrer-Policy, and Permissions-Policy.
/// </summary>
sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'sha256-1+DROQAKTZlEcPm7GPp54//iskyUpZgoetwc1Q+oHiM='; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' https://fonts.gstatic.com; img-src 'self' data: blob:; connect-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'";

        await next(context);
    }
}

// Marker for WebApplicationFactory<Program> (E2E tests).
public partial class Program { }
