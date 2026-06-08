using Microsoft.Extensions.DependencyInjection;

var builder = DistributedApplication.CreateBuilder(args);

var cache = builder.AddRedis("cache");

// GlitchTip container parameters
var secretKey = builder.AddParameter("glitchtip-secret-key", new GenerateParameterDefault(), secret: true);
var defaultFromEmail = builder.AddParameter("glitchtip-from-email", "email@example.com");

// GlitchTip provisioning parameters — zero-config defaults, overridable via Parameters:* configuration
var adminEmail = builder.AddParameter("glitchtip-admin-email", "admin@dev.local");
var adminPassword = builder.AddParameter("glitchtip-admin-password", "Admin1234!", secret: true);
var orgName = builder.AddParameter("glitchtip-org-name", "demo");
var projectName = builder.AddParameter("glitchtip-project-name", "demo");

// GlitchTip resources
var postgres = builder.AddPostgres("glitchtip-postgres")
    .WithImageTag("18")
    .WithDataVolume()
    .WithEnvironment("POSTGRES_HOST_AUTH_METHOD", "trust");

var data = postgres.AddDatabase("glitchtip-data");

var glitchtip = builder.AddContainer("glitchtip", "glitchtip/glitchtip", "6")
    .WithHttpEndpoint(targetPort: 8000)
    .WithExternalHttpEndpoints()
    .WithReferenceEnvironment(ReferenceEnvironmentInjectionFlags.None)
    .WithReference(data)
    .WithReference(cache)
    .WaitFor(postgres)
    .WithEnvironment("DATABASE_URL", ReferenceExpression.Create($"postgres://{postgres.Resource.UserNameReference}:{postgres.Resource.PasswordParameter}@{postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Host)}:{postgres.Resource.PrimaryEndpoint.Property(EndpointProperty.Port)}/{data.Resource.DatabaseName}"))
    .WithEnvironment("VALKEY_URL", cache.Resource.UriExpression)
    .WithEnvironment("SECRET_KEY", secretKey)
    .WithEnvironment("EMAIL_URL", "consolemail://")
    .WithEnvironment("DEFAULT_FROM_EMAIL", defaultFromEmail)
    .WithEnvironment("ENABLE_ADMIN", "False")
    .WithEnvironment("ENABLE_OPENAPI", "False")
    .WithEnvironment("GLITCHTIP_ENABLE_MCP", "False")
    .WithEnvironment("GLITCHTIP_ENABLE_DUCKDB", "False")
    .WithEnvironment("SERVER_ROLE", "all_in_one")
    .WithContainerCertificatePaths(
        defaultCertificateDirectoryPaths: ["/etc/ssl/certs", "/usr/local/share/ca-certificates"]
    )
    .WithVolume("glitchtip-uploads", "/code/uploads");

var glitchhttp = glitchtip.GetEndpoint("http");
glitchtip.WithEnvironment("GLITCHTIP_DOMAIN", glitchhttp);

// Health check with deferred URL — same pattern as the Redis DSN in the Aspire app model spec.
// glitchhttp.Url cannot be accessed until after endpoint allocation, so we capture it lazily.
string? glitchBaseUrl = null;
builder.Services.AddHealthChecks()
    .AddCheck("glitchtip", new GlitchTipHealthCheck(() => glitchBaseUrl));
glitchtip.WithHealthCheck("glitchtip");

builder.Eventing.Subscribe<ResourceEndpointsAllocatedEvent>(glitchtip.Resource, (_, ct) =>
{
    glitchBaseUrl = glitchhttp.Url;
    return Task.CompletedTask;
});

// Provision org/team/project and capture the DSN when GlitchTip becomes ready.
// Event publishing is synchronous and blocking, so dependent resources that WaitFor(glitchtip)
// will not start until this handler completes and glitchTipDsn is set.
string? glitchTipDsn = null;
builder.Eventing.Subscribe<ResourceReadyEvent>(glitchtip.Resource, async (_, ct) =>
{
    glitchTipDsn = await GlitchTipProvisioner.ProvisionAsync(
        glitchBaseUrl!, adminEmail, adminPassword, orgName, projectName, ct);
});

var apiService = builder.AddProject<Projects.GlitchTipDemo_ApiService>("apiservice")
    .WithReference(glitchhttp)
    .WaitFor(glitchtip)
    .WithEnvironment(ctx => ctx.EnvironmentVariables["Sentry__Dsn"] = glitchTipDsn ?? "")
    .WithHttpHealthCheck("/health");

builder.AddProject<Projects.GlitchTipDemo_Web>("webfrontend")
    .WithReference(glitchhttp)
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health")
    .WaitFor(glitchtip)
    .WithEnvironment(ctx => ctx.EnvironmentVariables["Sentry__Dsn"] = glitchTipDsn ?? "")
    .WithReference(cache)
    .WaitFor(cache)
    .WithReference(apiService)
    .WaitFor(apiService);

builder.Build().Run();