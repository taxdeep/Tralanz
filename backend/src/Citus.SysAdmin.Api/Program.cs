using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Modules;
using Citus.Platform.Core.Runtime;
using Citus.Platform.Core.Services;
using Citus.Platform.Infrastructure.Notifications;
using Citus.Platform.Infrastructure.Persistence;
using Citus.Platform.Infrastructure.Runtime;
using Citus.SysAdmin.Api.Control;
using Citus.SysAdmin.Api.Auth;
using Citus.SysAdmin.Api;
using Citus.Ui.Shared.Control;
using Citus.Ui.Shared.Shell;
using Infrastructure.PostgreSQL;
using Infrastructure.PostgreSQL.Company;
using Infrastructure.PostgreSQL.CompanyAccess;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Modules.Company.FeatureManagement;
using Modules.CompanyAccess.Memberships;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Optional exception monitoring. Mirror of the accounting API setup —
// see Citus.Accounting.Api/Program.cs for the rationale + override
// hint, and deploy/SENTRY.md for the DSN configuration.
builder.WebHost.UseSentry(options =>
{
    options.Dsn = builder.Configuration["Sentry:Dsn"]
        ?? Environment.GetEnvironmentVariable("SENTRY_DSN")
        ?? string.Empty;
    options.Release = builder.Configuration["CITUS_APP_VERSION"]
        ?? Environment.GetEnvironmentVariable("CITUS_APP_VERSION");
    options.Environment = builder.Environment.EnvironmentName;
    options.AttachStacktrace = true;
    options.SendDefaultPii = false;
    options.TracesSampleRate = 1.0;
});

var connectionString =
    builder.Configuration["CITUS_ACCOUNTING_DB"] ??
    builder.Configuration.GetConnectionString("AccountingCore");

if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "A PostgreSQL connection string is required. Configure ConnectionStrings:AccountingCore or CITUS_ACCOUNTING_DB.");
}

builder.Services.AddSingleton(new PlatformPostgresConnectionFactory(connectionString));
builder.Services.AddSingleton(new PostgreSqlConnectionFactory(connectionString));
builder.Services.AddSingleton<SysAdminPasswordHasher>();
// SMTP config now lives in the platform_smtp_config singleton row, not
// appsettings. Store + resolver decrypt the password through the
// PlatformSecretProtector so the in-memory snapshot is plaintext-ready
// for SmtpClient. See IPlatformEmailDeliveryConfigResolver.
builder.Services.AddSingleton<IPlatformSmtpConfigStore, PostgresPlatformSmtpConfigStore>();
builder.Services.AddSingleton<IPlatformEmailDeliveryConfigResolver, PlatformEmailDeliveryConfigResolver>();

// AI provider config — same singleton-row + encrypted-secret pattern.
// API key is decrypted at probe time via the SysAdmin Test connection
// flow; runtime IUnityAiProvider implementations land in a later batch.
builder.Services.AddHttpClient();
builder.Services.AddSingleton<IPlatformAiProviderConfigStore, PostgresPlatformAiProviderConfigStore>();
builder.Services.AddSingleton<IPlatformAiProviderProbe, HttpPlatformAiProviderProbe>();

// Database admin (pg_dump, VACUUM ANALYZE, table-size report). The
// service holds the raw connection string so it can spawn pg_dump
// with the right host / port / db / username + PGPASSWORD env var;
// list/maintenance reads run through PlatformPostgresConnectionFactory.
builder.Services.Configure<PlatformDatabaseAdminOptions>(
    builder.Configuration.GetSection(PlatformDatabaseAdminOptions.SectionName));
builder.Services.AddSingleton<IPlatformDatabaseAdminService>(sp =>
    new PostgresPlatformDatabaseAdminService(
        sp.GetRequiredService<PlatformPostgresConnectionFactory>(),
        connectionString!,
        sp.GetRequiredService<IOptions<PlatformDatabaseAdminOptions>>(),
        sp.GetRequiredService<ILogger<PostgresPlatformDatabaseAdminService>>()));
builder.Services.AddSingleton<PostgresPlatformMetadataRepository>();
builder.Services.AddScoped<IPlatformMetadataRepository>(sp => sp.GetRequiredService<PostgresPlatformMetadataRepository>());
builder.Services.AddSingleton<IModuleManifestStore>(sp => sp.GetRequiredService<PostgresPlatformMetadataRepository>());
builder.Services.AddScoped<IPlatformMetadataService, PlatformMetadataService>();
// P2.0 manifest runtime: manifests are validated once at startup; SysAdmin
// owns the platform_modules.manifest sync (Accounting.Api only validates).
builder.Services.AddSingleton<Citus.Platform.Core.ModuleManifests.CorePlatformModuleManifest>();
builder.Services.AddSingleton<IModuleManifest>(sp => sp.GetRequiredService<Citus.Platform.Core.ModuleManifests.CorePlatformModuleManifest>());
builder.Services.AddSingleton<Citus.Platform.Core.ModuleManifests.CoreCompanyModuleManifest>();
builder.Services.AddSingleton<IModuleManifest>(sp => sp.GetRequiredService<Citus.Platform.Core.ModuleManifests.CoreCompanyModuleManifest>());
builder.Services.AddSingleton<Citus.Platform.Core.ModuleManifests.CoreJobsModuleManifest>();
builder.Services.AddSingleton<IModuleManifest>(sp => sp.GetRequiredService<Citus.Platform.Core.ModuleManifests.CoreJobsModuleManifest>());
builder.Services.AddSingleton<Citus.Platform.Core.ModuleManifests.CoreExtensionModuleManifest>();
builder.Services.AddSingleton<IModuleManifest>(sp => sp.GetRequiredService<Citus.Platform.Core.ModuleManifests.CoreExtensionModuleManifest>());
builder.Services.AddSingleton<IModuleManifest, Citus.Modules.Tasks.Application.ModuleManifests.TaskModuleManifest>();
builder.Services.AddSingleton(sp => new ModuleRegistry(
    sp.GetServices<IModuleManifest>(),
    new ModuleManifestValidationOptions
    {
        KnownPermissions = CompanyMembershipPermissionCatalog.KnownTokens.ToHashSet(StringComparer.Ordinal),
    }));
builder.Services.AddSingleton<ModuleManifestSynchronizer>();
builder.Services.AddScoped<IPlatformBootstrapper>(sp => new PlatformCoreBootstrapper(
    sp.GetRequiredService<IPlatformMetadataRepository>(),
    sp.GetRequiredService<IPlatformMetadataService>(),
    sp.GetRequiredService<ModuleManifestSynchronizer>(),
    sp.GetRequiredService<IConfiguration>().GetValue<bool>("Platform:AllowManifestDowngrade")));
builder.Services.AddSingleton<ICompanyModuleCatalog, ManifestCompanyModuleCatalog>();
builder.Services.AddSingleton<ISchemaMigrationStatusReader, PostgreSqlSchemaMigrationStatusReader>();
builder.Services.AddSingleton<IModuleDataProbe, TaskModuleDataProbe>();
builder.Services.AddScoped<IPlatformGovernanceRepository, PostgresPlatformGovernanceRepository>();
builder.Services.AddScoped<IPlatformCompanyNameService, PostgresPlatformCompanyNameService>();
builder.Services.AddSingleton<IPlatformVerificationNotificationSender, SmtpPlatformVerificationNotificationSender>();
builder.Services.AddSingleton<IPlatformNotificationReadinessWorkflow, PlatformNotificationReadinessWorkflow>();
builder.Services.AddScoped<ISysAdminAuthRepository, PostgresSysAdminAuthRepository>();
builder.Services.AddScoped<ICompanyMembershipPermissionStore, PostgreSqlCompanyMembershipPermissionStore>();
builder.Services.AddScoped<ICompanyMembershipPermissionWorkflow, CompanyMembershipPermissionWorkflow>();
builder.Services.AddScoped<ICompanyMembershipGovernanceStore, PostgreSqlCompanyMembershipGovernanceStore>();
builder.Services.AddScoped<ICompanyMembershipGovernanceWorkflow, CompanyMembershipGovernanceWorkflow>();
// Per-company module-flag toggle (SysAdmin governance entry: Companies →
// Features). Both the store and the workflow are stateless beyond the
// connection-factory singleton + an in-process cache, so they live for
// the whole process — singleton workflow keeps the cache valid across
// requests.
builder.Services.AddSingleton<ICompanyModuleFlagStore>(sp => new PostgreSqlCompanyModuleFlagStore(
    sp.GetRequiredService<PostgreSqlConnectionFactory>(),
    sp.GetRequiredService<ICompanyModuleCatalog>()));
builder.Services.AddSingleton<ICompanyModuleFlagWorkflow>(sp => new CompanyModuleFlagWorkflow(
    sp.GetRequiredService<ICompanyModuleFlagStore>(),
    sp.GetRequiredService<ICompanyModuleCatalog>(),
    sp.GetRequiredService<ISchemaMigrationStatusReader>(),
    sp.GetServices<IModuleDataProbe>(),
    sp.GetRequiredService<ILogger<CompanyModuleFlagWorkflow>>()));
builder.Services.AddSingleton<IPlatformRuntimeStateRepository, PostgresPlatformRuntimeStateRepository>();
builder.Services.AddScoped<IPlatformFirstCompanyProvisioningRepository, PostgresPlatformFirstCompanyProvisioningRepository>();
builder.Services.Configure<SysAdminControlOptions>(builder.Configuration.GetSection(SysAdminControlOptions.SectionName));
builder.Services.Configure<SysAdminAuthOptions>(builder.Configuration.GetSection(SysAdminAuthOptions.SectionName));
builder.Services.AddSingleton<SysAdminControlState>();

// Runtime metrics (CPU / memory / DB / attachments) for the SysAdmin
// Overview tile cluster. Singleton so the per-process CPU baseline
// across calls is stable; PlatformAttachmentStorageOptions reads the
// optional PlatformAttachments:RootPath knob from appsettings.
builder.Services.Configure<PlatformAttachmentStorageOptions>(
    builder.Configuration.GetSection(PlatformAttachmentStorageOptions.SectionName));
builder.Services.AddSingleton<IPlatformRuntimeMetricsService, PlatformRuntimeMetricsService>();

// AES-GCM protector for SysAdmin-entered secrets (SMTP password, AI
// provider API key, etc). Reads the same PlatformIdentity:
// TotpProtectionKey config the TOTP protector uses, but with a
// distinct envelope prefix so the two cannot decrypt each other's
// payloads.
builder.Services.AddSingleton<IPlatformSecretProtector, PlatformSecretProtector>();

// Brute-force lockout: 5 fails in 15 min → 15-min temporary lock,
// 3 temp locks in 36 h → permanent lock. Both auth repos call this
// before / after password verification; the SysAdmin Locked Accounts
// page surfaces manual lifts for permanent bans.
builder.Services.AddSingleton<IPlatformLoginLockoutPolicy, PostgresPlatformLoginLockoutPolicy>();

// AI observability stores. The Accounting API writes to ai_request_logs
// + ai_job_runs every time UnityAiGateway runs; SysAdmin reads the
// platform-wide aggregations from the same DB to drive the Overview
// AI tile + the AI Activity page. Same connection string + DB as the
// Accounting API so we can read what they wrote.
builder.Services.AddSingleton<Citus.Modules.UnityAi.Application.Contracts.IAiJobRunStore,
    Infrastructure.PostgreSQL.UnityAi.PostgreSqlAiJobRunStore>();
builder.Services.AddSingleton<Citus.Modules.UnityAi.Application.Contracts.IAiRequestLogStore,
    Infrastructure.PostgreSQL.UnityAi.PostgreSqlAiRequestLogStore>();

// HTTP-layer rate limiting on /auth/login. Mirror of the Accounting
// API's policy — the SysAdmin lockout policy is account-scoped, this
// closes the orthogonal network-speed brute-force vector. See the
// matching block in Citus.Accounting.Api/Program.cs for rationale.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth-login", httpContext =>
    {
        var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "anonymous";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromSeconds(60),
                PermitLimit = 5,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    // Bootstrap-only paths (first SysAdmin account, first company, secret
    // rotation) are also vulnerable to network-speed probing but expected
    // to fire at very low cadence. 10/min is enough headroom for a fat-
    // fingered admin without giving an attacker much.
    options.AddPolicy("auth-bootstrap", httpContext =>
    {
        var partitionKey = httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "anonymous";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromSeconds(60),
                PermitLimit = 10,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

var app = builder.Build();
var runtimeSchemaManagementEnabled = ShouldApplyRuntimeSchemaManagement(app.Configuration, app.Environment);

await using (var startupScope = app.Services.CreateAsyncScope())
{
    var runtimeRepository = startupScope.ServiceProvider.GetRequiredService<IPlatformRuntimeStateRepository>();
    var controlState = startupScope.ServiceProvider.GetRequiredService<SysAdminControlState>();
    var authRepository = startupScope.ServiceProvider.GetRequiredService<ISysAdminAuthRepository>();
    var authOptions = startupScope.ServiceProvider.GetRequiredService<IOptions<SysAdminAuthOptions>>().Value;

    var smtpConfigStore = startupScope.ServiceProvider.GetRequiredService<IPlatformSmtpConfigStore>();
    var aiProviderConfigStore = startupScope.ServiceProvider.GetRequiredService<IPlatformAiProviderConfigStore>();
    var databaseAdminService = startupScope.ServiceProvider.GetRequiredService<IPlatformDatabaseAdminService>();
    var lockoutPolicy = startupScope.ServiceProvider.GetRequiredService<IPlatformLoginLockoutPolicy>();
    var metadataRepository = startupScope.ServiceProvider.GetRequiredService<IPlatformMetadataRepository>();
    var governanceRepository = startupScope.ServiceProvider.GetRequiredService<IPlatformGovernanceRepository>();
    var firstCompanyProvisioningRepository = startupScope.ServiceProvider.GetRequiredService<IPlatformFirstCompanyProvisioningRepository>();
    var companyModuleFlagStore = startupScope.ServiceProvider.GetRequiredService<ICompanyModuleFlagStore>();
    var companyMembershipPermissionStore = startupScope.ServiceProvider.GetRequiredService<ICompanyMembershipPermissionStore>();

    if (runtimeSchemaManagementEnabled)
    {
        app.Logger.LogWarning(
            "Runtime schema management is enabled for Citus.SysAdmin.Api. Production deployments should run migrations externally and leave this disabled.");

        await runtimeRepository.EnsureSchemaAsync(CancellationToken.None);
        await authRepository.EnsureSchemaAsync(CancellationToken.None);
        await smtpConfigStore.EnsureSchemaAsync(CancellationToken.None);
        await aiProviderConfigStore.EnsureSchemaAsync(CancellationToken.None);
        await databaseAdminService.EnsureSchemaAsync(CancellationToken.None);
        await lockoutPolicy.EnsureSchemaAsync(CancellationToken.None);
        await metadataRepository.EnsureSchemaAsync(CancellationToken.None);
        await governanceRepository.EnsureSchemaAsync(CancellationToken.None);
        await firstCompanyProvisioningRepository.EnsureSchemaAsync(CancellationToken.None);
        await companyModuleFlagStore.EnsureSchemaAsync(CancellationToken.None);
        // Backfill any existing membership rows whose permissions
        // still hold only legacy coarse tokens, so the new
        // fine-grained authorization paths see a consistent view.
        // Idempotent — re-runs are no-ops once expanded.
        await companyMembershipPermissionStore.EnsureSchemaAsync(CancellationToken.None);
    }
    else
    {
        app.Logger.LogInformation(
            "Runtime schema management is disabled for Citus.SysAdmin.Api; database migrations must be applied before startup.");
    }

    // P2.0: sync declared module manifests into platform_modules.json.manifest.
    // Fail-fast on validation/downgrade errors; idempotent across restarts
    // (unchanged manifests are not rewritten).
    var manifestSynchronizer = startupScope.ServiceProvider.GetRequiredService<ModuleManifestSynchronizer>();
    var allowManifestDowngrade = builder.Configuration.GetValue<bool>("Platform:AllowManifestDowngrade");
    var manifestSyncReport = await manifestSynchronizer.SyncAsync(allowManifestDowngrade, CancellationToken.None);
    app.Logger.LogInformation(
        "Module manifest sync complete: total={Total} inserted={Inserted} updated={Updated} unchanged={Unchanged}.",
        manifestSyncReport.Results.Count,
        manifestSyncReport.Inserted,
        manifestSyncReport.Updated,
        manifestSyncReport.Unchanged);

    if (authOptions.Bootstrap.IsActive(builder.Environment.IsDevelopment()))
    {
        // H14: refuse to seed a non-development host with the well-known
        // default 'change-me-now' password. The operator MUST set
        // SysAdminAuthentication__Bootstrap__Password (env-friendly form:
        // SysAdminAuthentication__Bootstrap__Password=... or
        // SysAdminAuthentication:Bootstrap:Password in appsettings) before
        // flipping AllowInNonDevelopment on. Without this gate, a
        // production deployment that ships with the upstream default would
        // expose the SysAdmin API to anyone who reads the public sample
        // config.
        if (authOptions.Bootstrap.IsDefaultPasswordInsecureForProduction(builder.Environment.IsDevelopment()))
        {
            const string remediation =
                "SysAdmin bootstrap is configured to seed a non-development host but " +
                "Bootstrap.Password is still the well-known default 'change-me-now'. " +
                "Set SysAdminAuthentication:Bootstrap:Password (env: " +
                "SysAdminAuthentication__Bootstrap__Password) to a strong unique value " +
                "before enabling AllowInNonDevelopment. Refusing to start with the " +
                "default password to prevent a credentialed-but-unprotected SysAdmin API.";
            app.Logger.LogCritical("{Remediation}", remediation);
            throw new InvalidOperationException(remediation);
        }

        await authRepository.EnsureBootstrapAccountAsync(
            authOptions.Bootstrap.Email,
            authOptions.Bootstrap.Password,
            authOptions.Bootstrap.DisplayName,
            CancellationToken.None);
    }

    var persistedMaintenance = await runtimeRepository.GetMaintenanceStateAsync(CancellationToken.None);
    if (persistedMaintenance is null)
    {
        await runtimeRepository.UpsertMaintenanceStateAsync(
            controlState.GetMaintenanceState().ToPlatformMaintenanceState(),
            CancellationToken.None);
    }
    else
    {
        controlState.SetMaintenanceState(persistedMaintenance.ToSummary());
    }
}

// Sentry request tracing. No-op when Sentry:Dsn is unset.
app.UseSentryTracing();

// Rate limiter must be wired before any rate-limited endpoint
// dispatches. Per-IP partitioning + fixed window — no queue, so excess
// requests get 429 immediately. See builder.Services.AddRateLimiter.
app.UseRateLimiter();

app.MapGet("/", () => Results.Ok(new
{
    service = "Citus.SysAdmin.Api",
    status = "platform-core-wired",
    purpose = "system administration and platform core control",
    core = "Citus.Platform.Core"
}));

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    service = "Citus.SysAdmin.Api",
    utc = DateTimeOffset.UtcNow
}));

var auth = app.MapGroup("/auth");
var core = app.MapGroup("/core")
    .AddEndpointFilter(RequireSysAdminSessionAsync);
var control = app.MapGroup("/control")
    .AddEndpointFilter(RequireSysAdminSessionAsync);

auth.MapPost(
    "/login",
    async (
        SysAdminLoginRequest request,
        ISysAdminAuthRepository authRepository,
        IOptions<SysAdminAuthOptions> authOptions,
        HttpContext httpContext,
        CancellationToken cancellationToken) =>
    {
        var sessionLifetime = TimeSpan.FromHours(Math.Max(authOptions.Value.SessionHours, 1));
        var result = await authRepository.AuthenticateAsync(
            request.Email,
            request.Password,
            sessionLifetime,
            httpContext.Connection.RemoteIpAddress?.ToString(),
            httpContext.Request.Headers.UserAgent.ToString(),
            cancellationToken);

        if (!result.Succeeded)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(new SysAdminSessionResponse
        {
            SessionToken = result.SessionToken,
            Session = ToSessionSummaryFromAuthentication(result)
        });
    })
    .RequireRateLimiting("auth-login");

auth.MapGet(
    "/setup",
    async (
        ISysAdminAuthRepository authRepository,
        IOptions<SysAdminAuthOptions> authOptions,
        IWebHostEnvironment environment,
        CancellationToken cancellationToken) =>
    {
        var status = await authRepository.GetSetupStatusAsync(cancellationToken);
        return Results.Ok(ToSetupStatusResponse(status, authOptions.Value, environment));
    });

auth.MapPost(
    "/setup/first-account",
    async (
        SysAdminFirstAccountSetupRequest request,
        ISysAdminAuthRepository authRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await authRepository.ProvisionFirstAccountAsync(
                request.Email,
                request.Password,
                request.DisplayName,
                cancellationToken);

            if (!result.Succeeded)
            {
                return Results.BadRequest(new
                {
                    message = result.FailureMessage,
                    code = result.FailureCode
                });
            }

            return Results.Created($"/auth/setup/first-account/{result.SysAdminAccountId}", result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    })
    .RequireRateLimiting("auth-bootstrap");

auth.MapPost(
    "/setup/company-decision",
    async (
        FirstCompanySetupDecisionRequest request,
        IPlatformRuntimeStateRepository runtimeRepository,
        ISysAdminAuthRepository authRepository,
        IOptions<SysAdminAuthOptions> authOptions,
        IWebHostEnvironment environment,
        CancellationToken cancellationToken) =>
    {
        await runtimeRepository.UpsertFirstCompanySetupStateAsync(
            new PlatformFirstCompanySetupState
            {
                DecisionStatus = request.CreateCompanyNow
                    ? PlatformFirstCompanySetupState.PendingDecisionStatus
                    : PlatformFirstCompanySetupState.DeferredDecisionStatus,
                DeferredAtUtc = request.CreateCompanyNow ? null : DateTimeOffset.UtcNow
            },
            cancellationToken);

        var status = await authRepository.GetSetupStatusAsync(cancellationToken);
        return Results.Ok(ToSetupStatusResponse(status, authOptions.Value, environment));
    })
    .AddEndpointFilter(RequireSysAdminSessionAsync);

auth.MapPost(
    "/setup/first-company",
    async (
        FirstCompanyProvisioningRequest request,
        HttpContext httpContext,
        IPlatformFirstCompanyProvisioningRepository provisioningRepository,
        CancellationToken cancellationToken) =>
    {
        var result = await provisioningRepository.ProvisionAsync(
            new PlatformFirstCompanyProvisioningCommand
            {
                SysAdminAccountId = GetAuthenticatedSession(httpContext).SysAdminAccountId,
                OwnerDisplayName = request.OwnerDisplayName,
                OwnerEmail = request.OwnerEmail,
                OwnerPassword = request.OwnerPassword,
                CompanyName = request.CompanyName,
                EntityType = request.EntityType,
                Industry = request.Industry,
                IncorporatedOn = request.IncorporatedOn,
                FiscalYearEnd = request.FiscalYearEnd,
                BusinessNumber = request.BusinessNumber,
                AccountCodeLength = request.AccountCodeLength,
                Phone = request.Phone,
                CompanyEmail = request.CompanyEmail,
                AddressLine = request.AddressLine,
                City = request.City,
                ProvinceState = request.ProvinceState,
                PostalCode = request.PostalCode,
                Country = request.Country,
                TemplateKey = request.TemplateKey,
                BaseCurrencyCode = request.BaseCurrencyCode
            },
            cancellationToken);

        return result.Succeeded
            ? Results.Ok(result)
            : Results.BadRequest(new
            {
                message = result.FailureMessage,
                code = result.FailureCode
            });
    })
    .AddEndpointFilter(RequireSysAdminSessionAsync);

auth.MapGet(
    "/session",
    async (
        HttpContext httpContext,
        ISysAdminAuthRepository authRepository,
        CancellationToken cancellationToken) =>
    {
        var sessionToken = ReadSysAdminSessionToken(httpContext);
        var result = await authRepository.ValidateSessionAsync(sessionToken, cancellationToken);

        return result.Succeeded
            ? Results.Ok(ToSessionSummaryFromValidation(result))
            : Results.Unauthorized();
    });

auth.MapPost(
    "/logout",
    async (
        HttpContext httpContext,
        ISysAdminAuthRepository authRepository,
        CancellationToken cancellationToken) =>
    {
        var sessionToken = ReadSysAdminSessionToken(httpContext);
        await authRepository.RevokeSessionAsync(sessionToken, cancellationToken);
        return Results.NoContent();
    });

auth.MapPost(
    "/rotate-secret",
    async (
        HttpContext httpContext,
        SysAdminRotateSecretRequest request,
        ISysAdminAuthRepository authRepository,
        CancellationToken cancellationToken) =>
    {
        var result = await authRepository.RotateSecretAsync(
            GetAuthenticatedSession(httpContext).SysAdminAccountId,
            request.CurrentPassword,
            request.NewPassword,
            cancellationToken);

        return result.Succeeded
            ? Results.Ok(result)
            : Results.BadRequest(new
            {
                message = result.FailureMessage,
                code = result.FailureCode
            });
    })
    .AddEndpointFilter(RequireSysAdminSessionAsync)
    .RequireRateLimiting("auth-bootstrap");

core.MapGet(
    "/",
    async (IPlatformMetadataRepository repository, IPlatformMetadataService service, CancellationToken cancellationToken) =>
    {
        await EnsurePlatformMetadataSchemaIfAllowedAsync(repository, runtimeSchemaManagementEnabled, cancellationToken);
        var modules = await service.ListModulesAsync(cancellationToken);
        var entities = await service.ListEntitiesAsync(cancellationToken);

        return Results.Ok(new
        {
            name = "Citus.Platform.Core",
            inspiration = "WebVella-style metadata-driven ERP kernel adapted for Citus",
            modulesRegistered = modules.Count,
            entitiesRegistered = entities.Count,
            capabilities = new[]
            {
                "bootstrap",
                "module-registry",
                "entity-metadata"
            }
        });
    });

core.MapPost(
    "/bootstrap",
    async (IPlatformBootstrapper bootstrapper, CancellationToken cancellationToken) =>
    {
        var report = await bootstrapper.BootstrapAsync(cancellationToken);
        return Results.Ok(report);
    });

core.MapGet(
    "/modules",
    async (IPlatformMetadataRepository repository, IPlatformMetadataService service, CancellationToken cancellationToken) =>
    {
        await EnsurePlatformMetadataSchemaIfAllowedAsync(repository, runtimeSchemaManagementEnabled, cancellationToken);
        var modules = await service.ListModulesAsync(cancellationToken);

        return Results.Ok(modules.Select(module => new
        {
            module.Id,
            module.Key,
            module.Name,
            module.Description,
            module.RoutePrefix,
            module.IsSystemModule,
            module.Capabilities,
            module.EntityNames
        }));
    });

core.MapGet(
    "/module-manifests",
    async (ModuleRegistry registry, IModuleManifestStore manifestStore, CancellationToken cancellationToken) =>
    {
        var nodes = await manifestStore.ListManifestNodesAsync(cancellationToken);
        var byKey = nodes.ToDictionary(static node => node.ModuleKey, StringComparer.Ordinal);

        var rows = registry.Modules.Select(manifest =>
        {
            byKey.TryGetValue(manifest.Id, out var node);
            return new Citus.Ui.Shared.Platform.PlatformModuleManifestSummary
            {
                Id = manifest.Id,
                Name = manifest.Name,
                Description = manifest.Description,
                Category = manifest.Category,
                Version = manifest.Version,
                ActivationMode = manifest.Activation.Mode,
                DefaultEnabled = manifest.Activation.DefaultEnabled,
                DependsOn = manifest.DependsOn,
                PostingContract = manifest.PostingContract,
                UninstallPolicy = manifest.UninstallPolicy,
                NavSections = manifest.NavContributions
                    .Select(static contribution => contribution.Section)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                LastSyncedVersion = node?.Version,
                LastSyncedAtUtc = node?.UpdatedAtUtc,
            };
        }).ToArray();

        return Results.Ok(rows);
    });

core.MapGet(
    "/entities",
    async (IPlatformMetadataRepository repository, IPlatformMetadataService service, CancellationToken cancellationToken) =>
    {
        await EnsurePlatformMetadataSchemaIfAllowedAsync(repository, runtimeSchemaManagementEnabled, cancellationToken);
        var entities = await service.ListEntitiesAsync(cancellationToken);

        return Results.Ok(entities.Select(entity => new
        {
            entity.Id,
            entity.ModuleKey,
            entity.Name,
            entity.Label,
            entity.LabelPlural,
            entity.StorageTable,
            entity.CompanyScoped,
            entity.SystemScoped,
            FieldCount = entity.Fields.Count
        }));
    });

core.MapGet(
    "/entities/{name}",
    async (string name, IPlatformMetadataRepository repository, IPlatformMetadataService service, CancellationToken cancellationToken) =>
    {
        await EnsurePlatformMetadataSchemaIfAllowedAsync(repository, runtimeSchemaManagementEnabled, cancellationToken);
        var entity = await service.GetEntityAsync(name, cancellationToken);

        return entity is null
            ? Results.NotFound(new
            {
                message = $"Entity '{name}' is not registered in the platform core."
            })
            : Results.Ok(entity);
    });

core.MapPost(
    "/entities",
    async (UpsertCoreEntityHttpRequest request, IPlatformMetadataRepository repository, IPlatformMetadataService service, CancellationToken cancellationToken) =>
    {
        await EnsurePlatformMetadataSchemaIfAllowedAsync(repository, runtimeSchemaManagementEnabled, cancellationToken);

        try
        {
            var entityDefinition = request.ToEntityDefinition();
            await service.UpsertEntityAsync(entityDefinition, cancellationToken);
            var stored = await service.GetEntityAsync(entityDefinition.Name, cancellationToken);
            return Results.Ok(stored);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

app.MapGet("/modules/accounting", () => Results.Ok(new
{
    key = PlatformModuleKeys.Accounting,
    status = "registered-through-platform-core",
    route = "/accounting"
}));

// Runtime metrics for the Overview tile cluster — CPU / memory / DB
// size / attachment usage. Returns null fields when a source isn't
// reachable (e.g. /proc on a Windows dev box) so the UI can render
// a graceful em-dash.
control.MapGet(
    "/runtime/metrics",
    async (IPlatformRuntimeMetricsService metricsService, CancellationToken cancellationToken) =>
    {
        var snapshot = await metricsService.GetSnapshotAsync(cancellationToken);
        return Results.Ok(snapshot);
    });

control.MapGet(
    "/context",
    async (HttpContext httpContext, SysAdminControlState state, IPlatformRuntimeStateRepository runtimeRepository,
        IPlatformCompanyNameService companies, CancellationToken cancellationToken) =>
    {
        await RefreshManagedCompaniesAsync(state, companies, cancellationToken);
        var persistedMaintenance = await GetMaintenanceStateAsync(runtimeRepository, state, cancellationToken);
        var operatorSummary = ToOperatorSummary(GetAuthenticatedSession(httpContext));
        return Results.Ok(state.GetContext(operatorSummary) with
        {
            MaintenanceState = persistedMaintenance
        });
    });

control.MapGet(
    "/companies",
    async (SysAdminControlState state, IPlatformCompanyNameService companies, CancellationToken cancellationToken) =>
    {
        await RefreshManagedCompaniesAsync(state, companies, cancellationToken);
        return Results.Ok(state.GetCompanies());
    });

control.MapGet(
    "/users",
    async (
        SysAdminControlState state,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var users = await governanceRepository.ListManagedUsersAsync(cancellationToken);
            return Results.Ok(users.Select(user => new ManagedUserSummary
            {
                Id = user.AccountId,
                DisplayName = user.DisplayName,
                Email = user.Email,
                Username = user.Username,
                IsActive = string.Equals(user.Status, "active", StringComparison.OrdinalIgnoreCase),
                IsSysAdmin = false,
                MfaMode = user.MfaMode,
                ActiveMfaRecoveryStatus = user.ActiveMfaRecoveryStatus,
                LastMfaResetAtUtc = user.LastMfaResetAtUtc,
                LastMfaResetReason = user.LastMfaResetReason,
                Roles = Array.Empty<string>(),
                CompanyCodes = user.CompanyCodes
            }));
        }
        catch
        {
            return Results.Ok(state.GetUsers());
        }
    });

control.MapGet(
    "/mfa-recovery-requests",
    async (
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        var requests = await governanceRepository.ListOpenMfaRecoveryRequestsAsync(cancellationToken);
        return Results.Ok(requests.Select(request => new Citus.Ui.Shared.Control.MfaRecoveryRequestSummary
        {
            RequestId = request.RequestId,
            AccountId = request.AccountId,
            DisplayName = request.DisplayName,
            Email = request.Email,
            Username = request.Username,
            CurrentMfaMode = request.CurrentMfaMode,
            Status = request.Status,
            RequestReason = request.RequestReason,
            RequestedAtUtc = request.RequestedAtUtc,
            ReviewReason = request.ReviewReason,
            ReviewedAtUtc = request.ReviewedAtUtc,
            ReviewedByDisplayName = request.ReviewedByDisplayName,
            ExecutionReason = request.ExecutionReason,
            ExecutedAtUtc = request.ExecutedAtUtc,
            ExecutedByDisplayName = request.ExecutedByDisplayName
        }));
    });

control.MapGet(
    "/accounts/{accountId}/mfa-recovery-history",
    async (
        UserId accountId,
        IPlatformGovernanceRepository governanceRepository,
        int? limit,
        CancellationToken cancellationToken) =>
    {
        var requests = await governanceRepository.ListAccountMfaRecoveryHistoryAsync(accountId, limit ?? 10, cancellationToken);
        return Results.Ok(requests.Select(request => new Citus.Ui.Shared.Control.MfaRecoveryRequestSummary
        {
            RequestId = request.RequestId,
            AccountId = request.AccountId,
            DisplayName = request.DisplayName,
            Email = request.Email,
            Username = request.Username,
            CurrentMfaMode = request.CurrentMfaMode,
            Status = request.Status,
            RequestReason = request.RequestReason,
            RequestedAtUtc = request.RequestedAtUtc,
            ReviewReason = request.ReviewReason,
            ReviewedAtUtc = request.ReviewedAtUtc,
            ReviewedByDisplayName = request.ReviewedByDisplayName,
            ExecutionReason = request.ExecutionReason,
            ExecutedAtUtc = request.ExecutedAtUtc,
            ExecutedByDisplayName = request.ExecutedByDisplayName
        }));
    });

control.MapGet(
    "/accounts/{accountId}/mfa-timeline",
    async (
        UserId accountId,
        IPlatformGovernanceRepository governanceRepository,
        int? limit,
        CancellationToken cancellationToken) =>
    {
        var events = await governanceRepository.ListAccountMfaTimelineAsync(accountId, limit ?? 20, cancellationToken);
        return Results.Ok(events.Select(ToPlatformMfaTimelineEntrySummary));
    });

control.MapGet(
    "/companies/{companyId}/memberships",
    async (
        CompanyId companyId,
        ICompanyMembershipPermissionStore membershipStore,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var memberships = await membershipStore.ListAsync(companyId, cancellationToken);

            return Results.Ok(memberships.Select(membership => new ManagedCompanyMembershipSummary
            {
                MembershipId = membership.MembershipId,
                CompanyId = membership.CompanyId,
                AccountId = membership.UserId,
                Email = membership.Email,
                Username = membership.Username,
                DisplayName = membership.DisplayName,
                Role = membership.Role,
                PermissionTokens = membership.PermissionTokens,
                IsActive = membership.IsActive,
                IsOwner = membership.IsOwner,
                UpdatedAt = membership.UpdatedAt
            }));
        }
        catch (Exception ex)
        {
            return Results.Problem(
                title: "Unable to load company memberships.",
                detail: ex.Message,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    });

control.MapGet(
    "/maintenance",
    async (SysAdminControlState state, IPlatformRuntimeStateRepository runtimeRepository, CancellationToken cancellationToken) =>
        Results.Ok(await GetMaintenanceStateAsync(runtimeRepository, state, cancellationToken)));

control.MapGet(
    "/notification-readiness",
    async (IPlatformNotificationReadinessWorkflow workflow, CancellationToken cancellationToken) =>
    {
        var state = await workflow.GetAsync(cancellationToken);
        return Results.Ok(ToNotificationReadinessSummary(state));
    });

control.MapGet(
    "/audit-events",
    async (
        int? limit,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        var events = await governanceRepository.ListRecentAuditEventsAsync(limit ?? 100, cancellationToken);
        return Results.Ok(events.Select(ToPlatformAuditEventSummary));
    });

control.MapPut(
    "/active-company/{companyId}",
    async (CompanyId companyId, HttpContext httpContext, SysAdminControlState state, IPlatformRuntimeStateRepository runtimeRepository,
        IPlatformCompanyNameService companies, CancellationToken cancellationToken) =>
    {
        await RefreshManagedCompaniesAsync(state, companies, cancellationToken);
        if (!state.TrySetActiveCompany(companyId, ToOperatorSummary(GetAuthenticatedSession(httpContext)), out var context))
        {
            return Results.NotFound(new
            {
                message = $"Company '{companyId}' is not managed by the SysAdmin control context."
            });
        }

        var maintenanceState = await GetMaintenanceStateAsync(runtimeRepository, state, cancellationToken);

        return Results.Ok(context! with
        {
            MaintenanceState = maintenanceState
        });
    });

control.MapPut(
    "/maintenance",
    async (MaintenanceUpdateRequest request, SysAdminControlState state, IPlatformRuntimeStateRepository runtimeRepository, CancellationToken cancellationToken) =>
    {
        var updatedState = state.UpdateMaintenance(request);
        var persistedState = await runtimeRepository.UpsertMaintenanceStateAsync(
            updatedState.ToPlatformMaintenanceState(),
            cancellationToken);

        state.SetMaintenanceState(persistedState.ToSummary());
        return Results.Ok(persistedState.ToSummary());
    });

control.MapPut(
    "/notification-readiness",
    async (
        NotificationReadinessUpdateRequest request,
        IPlatformRuntimeStateRepository runtimeRepository,
        IPlatformNotificationReadinessWorkflow workflow,
        CancellationToken cancellationToken) =>
    {
        await runtimeRepository.UpsertNotificationReadinessStateAsync(
            new PlatformNotificationReadinessState
            {
                ConfigPresent = request.ConfigPresent,
                TestStatus = request.TestStatus,
                LastTestedAtUtc = request.LastTestedAtUtc,
                VerificationReady = request.VerificationReady
            },
            cancellationToken);

        var report = await workflow.GetAsync(cancellationToken);
        return Results.Ok(ToNotificationReadinessSummary(report));
    });

control.MapPost(
    "/notification-readiness/test-send",
    async (
        NotificationTestSendRequest request,
        HttpContext httpContext,
        IPlatformNotificationReadinessWorkflow workflow,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var session = GetAuthenticatedSession(httpContext);
            var result = await workflow.SendTestAsync(
                request.Destination,
                string.IsNullOrWhiteSpace(request.RecipientDisplayName)
                    ? session.DisplayName
                    : request.RecipientDisplayName,
                cancellationToken);

            return Results.Ok(ToNotificationTestSendResult(result));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

control.MapPut(
    "/companies/{companyId}/name",
    async (CompanyId companyId, Citus.Ui.Shared.Business.CompanyNameUpdateRequest request,
        HttpContext httpContext, IPlatformCompanyNameService service, CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await service.RenameAsSysAdminAsync(
                companyId, GetAuthenticatedSession(httpContext).SysAdminAccountId, request.CompanyName, cancellationToken);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
        catch (InvalidOperationException ex) { return Results.BadRequest(new { message = ex.Message }); }
    });

control.MapPut(
    "/companies/{companyId}/status",
    async (
        CompanyId companyId,
        HttpContext httpContext,
        CompanyStatusUpdateRequest request,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await governanceRepository.SetCompanyStatusAsync(
                companyId,
                request.Status,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return result is null
                ? Results.NotFound(new
                {
                    message = $"Company '{companyId}' was not found."
                })
                : Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

control.MapPut(
    "/accounts/{accountId}/status",
    async (
        UserId accountId,
        HttpContext httpContext,
        AccountStatusUpdateRequest request,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await governanceRepository.SetAccountStatusAsync(
                accountId,
                request.Status,
                request.LockedUntilUtc,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return result is null
                ? Results.NotFound(new
                {
                    message = $"Account '{accountId}' was not found."
                })
                : Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

control.MapPost(
    "/accounts/{accountId}/password-reset",
    async (
        UserId accountId,
        HttpContext httpContext,
        AdminPasswordResetCommand request,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var password = AdminPasswordResetPolicy.NormalizePassword(request.NewPassword);
            var result = await governanceRepository.ResetAccountPasswordAsync(
                accountId, password, request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);
            return result is null
                ? Results.NotFound(new { message = $"Account '{accountId}' was not found." })
                : Results.Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    });

control.MapPost(
    "/accounts/{accountId}/password-reset-requests",
    async (
        UserId accountId,
        HttpContext httpContext,
        PasswordResetRequestCommand request,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await governanceRepository.RequestPasswordResetAsync(
                accountId,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return result is null
                ? Results.NotFound(new
                {
                    message = $"Account '{accountId}' was not found."
                })
                : Results.Accepted($"/control/accounts/{accountId}/password-reset-requests/{result.RequestId}", result);
        }
        catch (PlatformNotificationDeliveryException ex)
        {
            return Results.Problem(
                title: "Password reset delivery failed.",
                detail: ex.Message,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

control.MapPost(
    "/accounts/{accountId}/mfa-reset",
    async (
        UserId accountId,
        HttpContext httpContext,
        AccountMfaResetRequest request,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await governanceRepository.ResetAccountMfaAsync(
                accountId,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return result is null
                ? Results.NotFound(new
                {
                    message = $"Account '{accountId}' was not found."
                })
                : Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

control.MapPut(
    "/mfa-recovery-requests/{requestId:guid}/decision",
    async (
        Guid requestId,
        HttpContext httpContext,
        MfaRecoveryReviewRequest request,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await governanceRepository.ReviewMfaRecoveryRequestAsync(
                requestId,
                request.Decision,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return result is null
                ? Results.NotFound(new
                {
                    message = $"MFA recovery request '{requestId}' was not found."
                })
                : Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

control.MapPost(
    "/mfa-recovery-requests/{requestId:guid}/execute",
    async (
        Guid requestId,
        HttpContext httpContext,
        MfaRecoveryExecuteRequest request,
        IPlatformGovernanceRepository governanceRepository,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await governanceRepository.ExecuteMfaRecoveryRequestAsync(
                requestId,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return result is null
                ? Results.NotFound(new
                {
                    message = $"MFA recovery request '{requestId}' was not found."
                })
                : Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

control.MapPut(
    "/companies/{companyId}/memberships/{membershipId:guid}/role",
    async (
        CompanyId companyId,
        Guid membershipId,
        HttpContext httpContext,
        CompanyMembershipRoleUpdateRequest request,
        ICompanyMembershipGovernanceWorkflow workflow,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await workflow.ChangeRoleFromSysAdminAsync(
                companyId,
                membershipId,
                request.Role,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                message = ex.Message
            });
        }
    });

// ---------------------------------------------------------------------------
// Transfer company ownership.
//
// Atomic swap that flips is_owner between two memberships in the
// same company and reassigns the full owner permission preset to
// the new owner. The previous owner's permissions are left intact;
// the new owner inherits the catalog-wide token set so the
// in-process Permissions-are-truth model stays coherent.
// ---------------------------------------------------------------------------
control.MapPut(
    "/companies/{companyId}/memberships/{fromMembershipId:guid}/transfer-ownership",
    async (
        CompanyId companyId,
        Guid fromMembershipId,
        HttpContext httpContext,
        CompanyOwnershipTransferRequest request,
        ICompanyMembershipGovernanceWorkflow workflow,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await workflow.TransferOwnershipFromSysAdminAsync(
                companyId,
                fromMembershipId,
                request.ToMembershipId,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    });

// ---------------------------------------------------------------------------
// Apply a permission preset to a membership (one-click bulk assign).
//
// Presets live in the C# catalog (CompanyMembershipPermissionPresets);
// applying a preset expands it server-side and persists the union of
// the expansion plus any existing tokens (or replaces if the caller
// asks). Same audit row as a manual save lands in audit_logs.
// ---------------------------------------------------------------------------
control.MapGet(
    "/membership-permission-presets",
    (ICompanyMembershipPermissionWorkflow workflow) =>
        Results.Ok(workflow.GetAvailablePresets()));

control.MapPut(
    "/companies/{companyId}/memberships/{membershipId:guid}/permissions/preset",
    async (
        CompanyId companyId,
        Guid membershipId,
        HttpContext httpContext,
        CompanyMembershipPresetApplyRequest request,
        ICompanyMembershipPermissionWorkflow workflow,
        CancellationToken cancellationToken) =>
    {
        try
        {
            // SysAdmin governance pathway — the SysAdmin operator's
            // account id is recorded on the audit row (nullable);
            // there is no in-company actor check, mirroring how
            // ChangeRoleFromSysAdminAsync works.
            var actor = GetAuthenticatedSession(httpContext).SysAdminAccountId;
            var result = await workflow.ApplyPresetFromSysAdminAsync(
                companyId,
                membershipId,
                actor,
                request.PresetCode,
                request.Replace,
                cancellationToken);

            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    });

// ---------------------------------------------------------------------------
// Per-company module flags (SysAdmin → Companies → Features).
//
// Catalog-driven: only keys listed in CompanyModuleFlagCatalog can be
// toggled, and the GET response returns the full catalog merged with
// persisted state (missing rows surface as enabled=false). The PUT
// upserts and writes an audit_logs row in the same transaction.
// ---------------------------------------------------------------------------
control.MapGet(
    "/companies/{companyId}/module-flags",
    async (
        CompanyId companyId,
        ICompanyModuleFlagWorkflow workflow,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var flags = await workflow.ListAsync(companyId, cancellationToken);
            return Results.Ok(flags);
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    });

control.MapPut(
    "/companies/{companyId}/module-flags/{moduleKey}",
    async (
        CompanyId companyId,
        string moduleKey,
        HttpContext httpContext,
        CompanyModuleFlagUpdateRequest request,
        ICompanyModuleFlagWorkflow workflow,
        CancellationToken cancellationToken) =>
    {
        try
        {
            var result = await workflow.SetEnabledFromSysAdminAsync(
                companyId,
                moduleKey,
                request.Enabled,
                request.Reason,
                GetAuthenticatedSession(httpContext).SysAdminAccountId,
                cancellationToken);

            return Results.Ok(result);
        }
        catch (ModuleActivationBlockedException ex)
        {
            return Results.Conflict(new { message = ex.Message, reasons = ex.Reasons });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    });

// ---------------------------------------------------------------------------
// SMTP configuration (SysAdmin → Operations → SMTP).
//
// Singleton-row store on top of platform_smtp_config. Password column
// is AES-GCM ciphertext; the resolver decrypts at send time, the GET
// endpoint never returns the envelope or the plaintext — only a
// HasPassword flag so the UI can render "•••• configured".
// ---------------------------------------------------------------------------
control.MapGet(
    "/operations/smtp",
    async (IPlatformSmtpConfigStore store, CancellationToken cancellationToken) =>
    {
        var snapshot = await store.GetAsync(cancellationToken);
        return Results.Ok(snapshot ?? new PlatformSmtpConfigSnapshot(
            Provider: "disabled",
            FromEmail: string.Empty,
            FromDisplayName: "Tralanz Books",
            Host: string.Empty,
            Port: 587,
            UseSsl: true,
            Username: string.Empty,
            HasPassword: false,
            UpdatedAt: default,
            UpdatedByUserId: null));
    });

control.MapPut(
    "/operations/smtp",
    async (
        HttpContext httpContext,
        SmtpConfigHttpRequest request,
        IPlatformSmtpConfigStore store,
        IPlatformEmailDeliveryConfigResolver resolver,
        CancellationToken cancellationToken) =>
    {
        var operatorId = GetAuthenticatedSession(httpContext).SysAdminAccountId;

        var upsert = new PlatformSmtpConfigUpsertRequest(
            Provider: string.IsNullOrWhiteSpace(request.Provider) ? "disabled" : request.Provider,
            FromEmail: request.FromEmail ?? string.Empty,
            FromDisplayName: string.IsNullOrWhiteSpace(request.FromDisplayName)
                ? "Tralanz Books"
                : request.FromDisplayName,
            Host: request.Host ?? string.Empty,
            Port: request.Port ?? 587,
            UseSsl: request.UseSsl ?? true,
            Username: request.Username ?? string.Empty,
            NewPassword: request.NewPassword,
            ClearPassword: request.ClearPassword ?? false);

        try
        {
            var snapshot = await store.UpsertAsync(upsert, operatorId, cancellationToken);
            // Drop the resolver cache so the very next email send picks
            // up the freshly-saved values.
            resolver.Invalidate();
            return Results.Ok(snapshot);
        }
        catch (Exception ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    });

// ---------------------------------------------------------------------------
// AI provider configuration (SysAdmin → Operations → AI provider).
//
// Same singleton-row + encrypted-secret pattern as SMTP. API key is
// AES-GCM "secret-v1:..." in the api_key_protected column; the GET
// endpoint never returns it, only HasApiKey. Test connection probes
// the provider's cheapest auth-only endpoint.
// ---------------------------------------------------------------------------
control.MapGet(
    "/operations/ai-provider",
    async (IPlatformAiProviderConfigStore store, CancellationToken cancellationToken) =>
    {
        var snapshot = await store.GetAsync(cancellationToken);
        return Results.Ok(snapshot ?? new PlatformAiProviderConfigSnapshot(
            Provider: PlatformAiProviderKeys.Disabled,
            BaseUrl: null,
            Model: string.Empty,
            MaxTokens: 1024,
            Temperature: 0.7,
            HasApiKey: false,
            UpdatedAt: default,
            UpdatedByUserId: null));
    });

control.MapPut(
    "/operations/ai-provider",
    async (
        HttpContext httpContext,
        AiProviderConfigHttpRequest request,
        IPlatformAiProviderConfigStore store,
        CancellationToken cancellationToken) =>
    {
        var operatorId = GetAuthenticatedSession(httpContext).SysAdminAccountId;

        var upsert = new PlatformAiProviderConfigUpsertRequest(
            Provider: string.IsNullOrWhiteSpace(request.Provider) ? "disabled" : request.Provider,
            BaseUrl: request.BaseUrl,
            Model: request.Model ?? string.Empty,
            MaxTokens: request.MaxTokens ?? 1024,
            Temperature: request.Temperature ?? 0.7,
            NewApiKey: request.NewApiKey,
            ClearApiKey: request.ClearApiKey ?? false);

        try
        {
            var snapshot = await store.UpsertAsync(upsert, operatorId, cancellationToken);
            return Results.Ok(snapshot);
        }
        catch (Exception ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    });

control.MapPost(
    "/operations/ai-provider/test",
    async (
        IPlatformAiProviderConfigStore store,
        IPlatformAiProviderProbe probe,
        IPlatformSecretProtector protector,
        CancellationToken cancellationToken) =>
    {
        var snapshot = await store.GetAsync(cancellationToken);
        if (snapshot is null)
        {
            return Results.BadRequest(new
            {
                succeeded = false,
                message = "No AI provider has been configured yet. Save the form first."
            });
        }

        if (snapshot.Provider == PlatformAiProviderKeys.Disabled)
        {
            return Results.BadRequest(new
            {
                succeeded = false,
                message = "Provider is disabled. Pick OpenAI / Anthropic / Azure OpenAI to test."
            });
        }

        if (!snapshot.HasApiKey)
        {
            return Results.BadRequest(new
            {
                succeeded = false,
                message = "API key is not set. Save a key before testing."
            });
        }

        var envelope = await store.GetRawApiKeyAsync(cancellationToken);
        var plaintextKey = string.IsNullOrWhiteSpace(envelope) ? string.Empty : protector.Unprotect(envelope!);

        var result = await probe.ProbeAsync(
            snapshot.Provider,
            snapshot.BaseUrl,
            plaintextKey,
            snapshot.Model,
            cancellationToken);

        return Results.Ok(new
        {
            succeeded = result.Succeeded,
            httpStatus = result.HttpStatus,
            message = result.Message,
            elapsedMs = result.Elapsed?.TotalMilliseconds,
        });
    });

// ---------------------------------------------------------------------------
// Database admin (SysAdmin → Operations → Database).
//
// Three concerns:
//   * Backups   — POST /database/backups triggers pg_dump fire-and-forget.
//                 GET  /database/backups lists prior runs.
//                 GET  /database/backups/{id}/download streams the .sql file.
//   * VACUUM    — POST /database/maintenance/vacuum-analyze runs synchronously
//                 (Postgres yields internally so concurrent writes proceed).
//   * Sizes     — GET  /database/table-sizes reports pg_total_relation_size
//                 per user table for the "where is the data?" panel.
// ---------------------------------------------------------------------------
control.MapPost(
    "/operations/database/backups",
    async (
        HttpContext httpContext,
        IPlatformDatabaseAdminService dbAdmin,
        CancellationToken cancellationToken) =>
    {
        var operatorId = GetAuthenticatedSession(httpContext).SysAdminAccountId;
        try
        {
            var record = await dbAdmin.StartBackupAsync(operatorId, cancellationToken);
            return Results.Accepted($"/control/operations/database/backups/{record.Id}", record);
        }
        catch (Exception ex)
        {
            return Results.Problem(
                title: "Could not start backup.",
                detail: ex.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    });

control.MapGet(
    "/operations/database/backups",
    async (
        IPlatformDatabaseAdminService dbAdmin,
        int? limit,
        CancellationToken cancellationToken) =>
    {
        var records = await dbAdmin.ListBackupsAsync(limit ?? 25, cancellationToken);
        return Results.Ok(records);
    });

control.MapGet(
    "/operations/database/backups/{backupId:guid}/download",
    async (
        Guid backupId,
        IPlatformDatabaseAdminService dbAdmin,
        CancellationToken cancellationToken) =>
    {
        var record = await dbAdmin.GetBackupAsync(backupId, cancellationToken);
        if (record is null)
        {
            return Results.NotFound(new { message = $"Backup '{backupId}' was not found." });
        }
        if (record.Status != PlatformDatabaseStatuses.Succeeded)
        {
            return Results.BadRequest(new
            {
                message = $"Backup is not downloadable yet (status '{record.Status}')."
            });
        }
        if (string.IsNullOrWhiteSpace(record.FilePath) || !File.Exists(record.FilePath))
        {
            return Results.NotFound(new { message = "Backup file is missing on disk." });
        }

        var fileName = Path.GetFileName(record.FilePath);
        var stream = File.OpenRead(record.FilePath);
        return Results.File(stream, "application/sql", fileName);
    });

control.MapPost(
    "/operations/database/maintenance/vacuum-analyze",
    async (
        HttpContext httpContext,
        IPlatformDatabaseAdminService dbAdmin,
        CancellationToken cancellationToken) =>
    {
        var operatorId = GetAuthenticatedSession(httpContext).SysAdminAccountId;
        var run = await dbAdmin.RunVacuumAnalyzeAsync(operatorId, cancellationToken);
        return Results.Ok(run);
    });

control.MapGet(
    "/operations/database/maintenance",
    async (
        IPlatformDatabaseAdminService dbAdmin,
        int? limit,
        CancellationToken cancellationToken) =>
    {
        var runs = await dbAdmin.ListMaintenanceRunsAsync(limit ?? 25, cancellationToken);
        return Results.Ok(runs);
    });

control.MapGet(
    "/operations/database/table-sizes",
    async (
        IPlatformDatabaseAdminService dbAdmin,
        int? limit,
        CancellationToken cancellationToken) =>
    {
        var sizes = await dbAdmin.GetTableSizesAsync(limit ?? 50, cancellationToken);
        return Results.Ok(sizes);
    });

control.MapPost(
    "/operations/smtp/test",
    async (
        SmtpTestSendHttpRequest request,
        IPlatformVerificationNotificationSender sender,
        IPlatformEmailDeliveryConfigResolver resolver,
        CancellationToken cancellationToken) =>
    {
        if (string.IsNullOrWhiteSpace(request.ToEmail) ||
            !request.ToEmail.Contains('@', StringComparison.Ordinal))
        {
            return Results.BadRequest(new { message = "Test recipient email is required." });
        }

        // Force a fresh read so a save-then-test sequence sees the new
        // values immediately.
        resolver.Invalidate();

        var result = await sender.SendVerificationAsync(
            new PlatformVerificationNotificationMessage
            {
                DispatchId = Guid.NewGuid(),
                UserId = default,
                Purpose = "notification_test",
                Destination = request.ToEmail.Trim(),
                RecipientDisplayName = "SMTP test recipient",
                VerificationCode = "000000",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
            },
            cancellationToken);

        return Results.Ok(new
        {
            succeeded = result.Succeeded,
            providerKey = result.ProviderKey,
            failureMessage = result.FailureMessage,
        });
    });

// ---------------------------------------------------------------------------
// Locked accounts (SysAdmin → Operations → Locked Accounts).
//
// Lists active brute-force lockouts (temporary 15-min and permanent
// bans). Lift releases a single lockout — for permanent bans the
// policy also flips the underlying account's status back to 'active'.
// Emergency CLI lives at deploy/ubuntu24/lift-sysadmin-lockout.sh for
// the rare case where a SysAdmin locks themselves out.
// ---------------------------------------------------------------------------
control.MapGet(
    "/operations/lockouts",
    async (IPlatformLoginLockoutPolicy lockoutPolicy, CancellationToken cancellationToken) =>
    {
        var lockouts = await lockoutPolicy.ListActiveLockoutsAsync(cancellationToken);
        return Results.Ok(lockouts);
    });

// AI activity (Operations → AI Activity). Pure read-only: the
// Accounting API + UnityAiGateway write to ai_request_logs and
// ai_job_runs every time the AI does anything; this endpoint
// aggregates the platform-wide view for the SysAdmin tile cluster
// + the dedicated activity page.
control.MapGet(
    "/operations/ai-activity",
    async (
        Citus.Modules.UnityAi.Application.Contracts.IAiRequestLogStore requestLogStore,
        Citus.Modules.UnityAi.Application.Contracts.IAiJobRunStore jobRunStore,
        string? window,
        int? recentLimit,
        CancellationToken cancellationToken) =>
    {
        var (windowStart, windowKey) = ResolveAiActivityWindow(window);
        var summary = await requestLogStore.GetPlatformSummaryAsync(windowStart, cancellationToken);
        var recentCalls = await requestLogStore.GetRecentPlatformAsync(
            recentLimit ?? 100, cancellationToken);
        var recentJobs = await jobRunStore.GetRecentPlatformAsync(
            Math.Min(recentLimit ?? 50, 50), cancellationToken);

        return Results.Ok(new
        {
            window = windowKey,
            summary,
            recentCalls,
            recentJobs,
        });
    });

control.MapPost(
    "/operations/lockouts/{lockoutId:guid}/lift",
    async (
        Guid lockoutId,
        HttpContext httpContext,
        LockoutLiftHttpRequest request,
        IPlatformLoginLockoutPolicy lockoutPolicy,
        CancellationToken cancellationToken) =>
    {
        var operatorId = GetAuthenticatedSession(httpContext).SysAdminAccountId;
        var result = await lockoutPolicy.LiftLockoutAsync(
            lockoutId, operatorId, request.Reason ?? string.Empty, cancellationToken);

        return result.Succeeded
            ? Results.Ok(new { succeeded = true })
            : Results.BadRequest(new { message = result.FailureReason });
    });

app.Run();

static async Task RefreshManagedCompaniesAsync(SysAdminControlState state, IPlatformCompanyNameService service, CancellationToken cancellationToken)
{
    var companies = await service.ListCompaniesAsync(cancellationToken);
    state.ApplyCompanies(companies.Select(company => new CompanyWorkspaceSummary
    {
        Id = company.Id, CompanyCode = company.CompanyCode, CompanyName = company.CompanyName,
        BaseCurrencyCode = company.BaseCurrencyCode, MultiCurrencyEnabled = company.MultiCurrencyEnabled,
        Status = company.Status, MemberCount = company.MemberCount
    }).ToArray());
}

static async Task<MaintenanceStateSummary> GetMaintenanceStateAsync(
    IPlatformRuntimeStateRepository runtimeRepository,
    SysAdminControlState controlState,
    CancellationToken cancellationToken)
{
    var persistedState = await runtimeRepository.GetMaintenanceStateAsync(cancellationToken);

    if (persistedState is null)
    {
        return controlState.GetMaintenanceState();
    }

    var summary = persistedState.ToSummary();
    controlState.SetMaintenanceState(summary);
    return summary;
}

static async ValueTask<object?> RequireSysAdminSessionAsync(
    EndpointFilterInvocationContext context,
    EndpointFilterDelegate next)
{
    var httpContext = context.HttpContext;
    var authRepository = httpContext.RequestServices.GetRequiredService<ISysAdminAuthRepository>();
    var validation = await authRepository.ValidateSessionAsync(
        ReadSysAdminSessionToken(httpContext),
        httpContext.RequestAborted);

    if (!validation.Succeeded)
    {
        return Results.Unauthorized();
    }

    // H14: the must-change-password state is surfaced on the session summary and
    // enforced by the SysAdmin UI (LoginPage redirects a flagged account to the
    // rotate-password page on first login). A server-side 403 gate was considered
    // but omitted to avoid any chance of locking the operator out of the rotate
    // flow itself before the Blazor shell's data-load paths are runtime-verified
    // against a flagged session; it can be layered on later once that's tested.
    httpContext.Items[typeof(SysAdminAuthSessionSummary)] = ToSessionSummaryFromValidation(validation);
    return await next(context);
}

static (DateTimeOffset windowStart, string windowKey) ResolveAiActivityWindow(string? window)
{
    var now = DateTimeOffset.UtcNow;
    return (window ?? "24h").Trim().ToLowerInvariant() switch
    {
        "7d" => (now.AddDays(-7), "7d"),
        "30d" => (now.AddDays(-30), "30d"),
        _ => (now.AddHours(-24), "24h"),
    };
}

static SysAdminAuthSessionSummary GetAuthenticatedSession(HttpContext httpContext)
{
    if (httpContext.Items.TryGetValue(typeof(SysAdminAuthSessionSummary), out var session) &&
        session is SysAdminAuthSessionSummary summary)
    {
        return summary;
    }

    throw new InvalidOperationException("SysAdmin session is required.");
}

static SysAdminOperatorSummary ToOperatorSummary(SysAdminAuthSessionSummary session) =>
    new()
    {
        DisplayName = session.DisplayName,
        Email = session.Email,
        Roles = session.Roles
    };

static string ReadSysAdminSessionToken(HttpContext httpContext) =>
    httpContext.Request.Headers[SysAdminAuthConstants.SessionHeaderName].ToString().Trim();

static SysAdminAuthSessionSummary ToSessionSummaryFromAuthentication(SysAdminAuthenticationResult result) =>
    new()
    {
        SysAdminAccountId = result.SysAdminAccountId,
        Email = result.Email,
        DisplayName = result.DisplayName,
        Roles = result.Roles,
        ExpiresAtUtc = result.ExpiresAtUtc,
        MustChangePassword = result.MustChangePassword
    };

static SysAdminAuthSessionSummary ToSessionSummaryFromValidation(SysAdminSessionValidationResult result) =>
    new()
    {
        SysAdminAccountId = result.SysAdminAccountId,
        Email = result.Email,
        DisplayName = result.DisplayName,
        Roles = result.Roles,
        ExpiresAtUtc = result.ExpiresAtUtc,
        MustChangePassword = result.MustChangePassword
    };

static NotificationReadinessSummary ToNotificationReadinessSummary(PlatformNotificationReadinessReport state) =>
    new()
    {
        ConfigPresent = state.ConfigPresent,
        TestStatus = state.TestStatus,
        LastTestedAtUtc = state.LastTestedAtUtc,
        VerificationReady = state.VerificationReady,
        IsVerificationDeliveryReady = state.IsVerificationDeliveryReady,
        BlockingReason = state.BlockingReason,
        ConfigurationError = state.ConfigurationError
    };

static NotificationTestSendResult ToNotificationTestSendResult(PlatformNotificationTestSendResult result) =>
    new()
    {
        Succeeded = result.Succeeded,
        ProviderKey = result.ProviderKey,
        Destination = result.Destination,
        FailureMessage = result.FailureMessage,
        Readiness = ToNotificationReadinessSummary(result.Readiness)
    };

static SysAdminSetupStatusResponse ToSetupStatusResponse(
    SysAdminSetupStatus status,
    SysAdminAuthOptions options,
    IWebHostEnvironment environment) =>
    new()
    {
        SetupStage = status.SetupStage,
        AccountCount = status.AccountCount,
        CompanyCount = status.CompanyCount,
        OwnerMembershipCount = status.OwnerMembershipCount,
        HasAnyAccount = status.HasAnyAccount,
        HasAnyCompany = status.HasAnyCompany,
        HasAnyOwnerMembership = status.HasAnyOwnerMembership,
        SetupRequired = status.SetupRequired,
        BusinessInitializationPending = status.BusinessInitializationPending,
        BusinessReady = status.BusinessReady,
        FirstCompanySetupRequired = status.FirstCompanySetupRequired,
        FirstCompanySetupDeferred = status.FirstCompanySetupDeferred,
        FirstCompanySetupDeferredAtUtc = status.FirstCompanySetupDeferredAtUtc,
        BootstrapSeedingEnabled = options.Bootstrap.Enabled,
        BootstrapSeedingActive = options.Bootstrap.IsActive(environment.IsDevelopment()),
        BootstrapEmailHint = string.IsNullOrWhiteSpace(options.Bootstrap.Email)
            ? string.Empty
            : options.Bootstrap.Email.Trim().ToLowerInvariant()
    };

static PlatformAuditEventSummary ToPlatformAuditEventSummary(PlatformAuditEvent auditEvent) =>
    new()
    {
        AuditId = auditEvent.AuditId,
        CompanyId = auditEvent.CompanyId,
        CompanyCode = auditEvent.CompanyCode,
        CompanyName = auditEvent.CompanyName,
        ScopeLabel = auditEvent.ScopeLabel,
        ActorType = auditEvent.ActorType,
        ActorId = auditEvent.ActorId,
        ActorDisplayName = auditEvent.ActorDisplayName,
        ActorEmail = auditEvent.ActorEmail,
        EntityType = auditEvent.EntityType,
        EntityId = auditEvent.EntityId,
        EntityLabel = auditEvent.EntityLabel,
        Action = auditEvent.Action,
        ActionLabel = auditEvent.ActionLabel,
        Detail = auditEvent.Detail,
        Reason = auditEvent.Reason,
        Highlights = auditEvent.Highlights,
        CreatedAtUtc = auditEvent.CreatedAtUtc
    };

static PlatformMfaTimelineEntrySummary ToPlatformMfaTimelineEntrySummary(PlatformAuditEvent auditEvent) =>
    new()
    {
        Action = auditEvent.Action,
        ActionLabel = auditEvent.ActionLabel,
        Detail = auditEvent.Detail,
        Reason = auditEvent.Reason,
        ActorType = auditEvent.ActorType,
        ActorDisplayName = auditEvent.ActorDisplayName,
        CreatedAtUtc = auditEvent.CreatedAtUtc
    };

static bool ShouldApplyRuntimeSchemaManagement(
    IConfiguration configuration,
    IHostEnvironment environment)
{
    var configured = configuration.GetValue<bool?>("SchemaManagement:ApplyOnStartup")
        ?? configuration.GetValue<bool?>("Tralanz:SchemaManagement:ApplyOnStartup");

    return configured ?? environment.IsDevelopment();
}

static Task EnsurePlatformMetadataSchemaIfAllowedAsync(
    IPlatformMetadataRepository repository,
    bool runtimeSchemaManagementEnabled,
    CancellationToken cancellationToken) =>
    runtimeSchemaManagementEnabled
        ? repository.EnsureSchemaAsync(cancellationToken)
        : Task.CompletedTask;

file sealed class FirstCompanySetupDecisionRequest
{
    public bool CreateCompanyNow { get; init; }
}

file sealed class FirstCompanyProvisioningRequest
{
    public string OwnerDisplayName { get; init; } = string.Empty;

    public string OwnerEmail { get; init; } = string.Empty;

    public string OwnerPassword { get; init; } = string.Empty;

    public string CompanyName { get; init; } = string.Empty;

    public string EntityType { get; init; } = string.Empty;

    public string Industry { get; init; } = string.Empty;

    public DateTime? IncorporatedOn { get; init; }

    public string FiscalYearEnd { get; init; } = string.Empty;

    public string BusinessNumber { get; init; } = string.Empty;

    public int AccountCodeLength { get; init; }

    public string Phone { get; init; } = string.Empty;

    public string CompanyEmail { get; init; } = string.Empty;

    public string AddressLine { get; init; } = string.Empty;

    public string City { get; init; } = string.Empty;

    public string ProvinceState { get; init; } = string.Empty;

    public string PostalCode { get; init; } = string.Empty;

    public string Country { get; init; } = string.Empty;

    public string TemplateKey { get; init; } = string.Empty;

    public string BaseCurrencyCode { get; init; } = string.Empty;
}
