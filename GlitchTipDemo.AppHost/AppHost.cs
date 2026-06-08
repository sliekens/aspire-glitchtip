var builder = DistributedApplication.CreateBuilder(args);

var cache = builder.AddRedis("cache");

// GlitchTip parameters
var secretKey = builder.AddParameter("glitchtip-secret-key", new GenerateParameterDefault(), secret: true);
var defaultFromEmail = builder.AddParameter("glitchtip-from-email", "email@example.com");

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

var apiService = builder.AddProject<Projects.GlitchTipDemo_ApiService>("apiservice")
    .WithReference(glitchhttp)
    .WithHttpHealthCheck("/health");

builder.AddProject<Projects.GlitchTipDemo_Web>("webfrontend")
    .WithReference(glitchhttp)
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health")
    .WithReference(cache)
    .WaitFor(cache)
    .WithReference(apiService)
    .WaitFor(apiService);

builder.Build().Run();