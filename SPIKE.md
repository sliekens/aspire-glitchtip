# GlitchTip + Aspire Integration Spike

This document captures the design, implementation decisions, and pitfalls discovered while
building a zero-config GlitchTip integration for Aspire. The goal was end-to-end
automation: `aspire start` sets up GlitchTip with an org, team, and project and injects the
DSN into dependent services — no manual steps, optional parameter overrides.

## What was built

Three files implement the integration:

| File                                          | Role                                                               |
| --------------------------------------------- | ------------------------------------------------------------------ |
| `GlitchTipDemo.AppHost/GlitchTipSetup.cs`     | Provisioning logic (four classes)                                  |
| `GlitchTipDemo.AppHost/AppHost.cs`            | Wires provisioning into the Aspire resource graph                  |
| `GlitchTipDemo.ServiceDefaults/Extensions.cs` | `WithSentry()` extension that configures the SDK from `Sentry:Dsn` |

---

## Architecture

### AppHost wiring

```
Parameters (with defaults)
  glitchtip-admin-email    = admin@dev.local
  glitchtip-admin-password = Admin1234!  (secret)
  glitchtip-org-name       = demo
  glitchtip-project-name   = demo

glitchtip (container)
  ← WaitFor: glitchtip-postgres
  ← WithHealthCheck: GlitchTipHealthCheck (probes /api/0/)
  ← ResourceReadyEvent → GlitchTipProvisioner.ProvisionAsync(...)
                           sets glitchTipDsn

apiservice, webfrontend (projects)
  ← WaitFor: glitchtip             (blocks until ResourceReadyEvent handlers complete)
  ← WithEnvironment: Sentry__Dsn = glitchTipDsn
```

`ResourceReadyEvent` is published by Aspire's health-check service after the resource
passes its health check. Aspire awaits all event handlers before completing the state
transition, so `WaitFor(glitchtip)` is only satisfied after the provisioner sets
`glitchTipDsn`. The `WithEnvironment` callback therefore always sees the final DSN.

### Provisioning classes (single responsibility)

**`GlitchTipHealthCheck`**  
Probes `GET /api/0/` which returns `{"version":"0",...}` with HTTP 200 when GlitchTip is
ready. The correct health endpoint in GlitchTip v6 is `/api/0/`, not `/api/0/_health/`
(that path does not exist).

The URL is injected via a factory delegate because `EndpointReference.Url` is not available
until after endpoint allocation, which happens after the host starts.

**`GlitchTipAuthClient`**  
Handles authentication against GlitchTip v6's allauth headless (browser) flow:

```
GET  /_allauth/browser/v1/auth/session  → sets csrftoken cookie
POST /_allauth/browser/v1/auth/signup   → creates admin user (first run)
  OR
POST /_allauth/browser/v1/auth/login    → authenticates existing user
POST /api/0/api-tokens/                 → exchanges session for Bearer token
```

CSRF notes:

- The initial `GET /session` returns HTTP 401 but still sets `csrftoken`. That is expected.
- Django rotates `csrftoken` after a successful `signup` or `login`. The `CookieContainer`
  updates automatically. `GetCsrfToken()` must be called **after** the session call — not
  before — to get the post-rotation value for the token creation request.
- GlitchTip v6 dropped the `/api/0/auth/*` endpoints used by Sentry SDK integrations.
  Browser-mode allauth is the only supported path.

**`GlitchTipApiClient`**  
Idempotent CRUD via Bearer token. Check-before-create for all three resources because the
API's conflict handling is inconsistent: org creation returns 403 on duplicate, team
creation returns 500, and project creation silently appends a numeric suffix to the slug.
The check-before-create pattern avoids all of those.

**`GlitchTipProvisioner`**  
Orchestrates the two clients: resolves parameter values, calls `GlitchTipAuthClient` to get
a token, calls `GlitchTipApiClient` to ensure org / team / project, retrieves the DSN, and
rewrites the DSN host.

DSN host rewriting: GlitchTip generates DSN URLs using `GLITCHTIP_DOMAIN`, which is the
container's internal address (`glitchtip.dev.internal:8000`). Services running on the host
need the externally mapped port. `RewriteDsnHost` replaces scheme, host, and port with
those of the Aspire-allocated external endpoint URL.

---

## Parameter resources (zero config with overrides)

```csharp
var adminEmail    = builder.AddParameter("glitchtip-admin-email", "admin@dev.local");
var adminPassword = builder.AddParameter("glitchtip-admin-password", "Admin1234!", secret: true);
var orgName       = builder.AddParameter("glitchtip-org-name", "demo");
var projectName   = builder.AddParameter("glitchtip-project-name", "demo");
```

The defaults are in code. Override via standard Aspire parameter configuration:

```json
// appsettings.json or user secrets for the AppHost
{
  "Parameters:glitchtip-admin-email": "ops@company.com",
  "Parameters:glitchtip-admin-password": "...",
  "Parameters:glitchtip-org-name": "my-company",
  "Parameters:glitchtip-project-name": "my-app"
}
```

---

## Service-side SDK configuration

`Extensions.cs` in `ServiceDefaults` exposes:

```csharp
builder.WebHost.WithSentry();
```

`UseSentry()` binds `SentryOptions` from `IConfiguration` automatically. The `Sentry:Dsn`
configuration key (and equivalently the `Sentry__Dsn` environment variable) is bound by the
Sentry SDK before any explicit `configure` action runs. The configure action only sets
non-DSN options (sample rate, logs, session tracking):

```csharp
builder.UseSentry(options =>
{
    options.TracesSampleRate = 1;
    options.EnableLogs = true;
    options.AutoSessionTracking = false;
});
```

The AppHost provisioner sets `Sentry__Dsn` via `WithEnvironment` for each dependent project.
Because `WaitFor(glitchtip)` blocks until provisioning is complete, the env var is always
set before the process starts.

---

## Pitfalls discovered

### 1. Hardcoded DSN key in the configure action

The original `WithSentry()` constructed the DSN inline:

```csharp
// WRONG — this overrides the config-bound Sentry:Dsn
builder.UseSentry(options =>
{
    UriBuilder uriBuilder = new(builder.GetSetting("GLITCHTIP_HTTP")!)
    {
        UserName = "23d68e9ad515492cb8f6e52ced95079e",  // hardcoded stale key
        Path = "/1"
    };
    options.Dsn = uriBuilder.Uri.ToString();
});
```

The `configure` action runs **after** configuration binding, so setting `options.Dsn`
explicitly overwrites whatever the provisioner injected. The host part appeared correct (the
endpoint reference was live) but the key was stale. This produced an HTTP 403 from
GlitchTip on every envelope submission.

Fix: do not set `options.Dsn` in the configure action. Let the SDK read it from
`Sentry:Dsn` / `Sentry__Dsn`.

### 2. Health endpoint

GlitchTip v6 does not expose `/api/0/_health/`. Use `GET /api/0/` instead — it returns
HTTP 200 with a JSON body once the service is up.

### 3. CSRF token must be read after login, not before

Django rotates `csrftoken` on successful authentication. Code that reads the CSRF token
before `POST /login` and caches it will send the pre-rotation value to `POST /api-tokens/`,
getting a 403 CSRF failure. Always call `GetCsrfToken()` after the session is established.

### 4. DSN URL from GlitchTip uses the internal container address

`GLITCHTIP_DOMAIN` is the value GlitchTip embeds in DSN URLs. In an Aspire dev environment
this is the container's internal address, not reachable from host processes. The provisioner
must rewrite the DSN host to the externally allocated endpoint URL.

---

## What a proper Aspire integration package would look like

This spike is a single-file AppHost-side script. A proper package would:

- Ship as a NuGet package (`Aspire.GlitchTip` or similar)
- Expose an `AddGlitchTip(builder, ...)` extension on `IDistributedApplicationBuilder`
- Internalize `GlitchTipHealthCheck`, `GlitchTipAuthClient`, `GlitchTipApiClient`,
  `GlitchTipProvisioner`
- Return an `IResourceBuilder<GlitchTipResource>` typed resource for `WithReference`
- Provide a client-side package (`Aspire.Client.GlitchTip`) with a
  `builder.AddGlitchTip()` extension on `IHostApplicationBuilder` that reads the
  connection string injected by the AppHost resource and configures the Sentry SDK
- Use `IResourceLifecycleHook` or the existing `ResourceReadyEvent` pattern for provisioning
- Expose the DSN as a connection string resource (not a raw env var) so the client package
  can use `builder.Configuration.GetConnectionString("glitchtip")` in the standard Aspire
  way

---

## Running the demo

Prerequisites: Docker, .NET 10, Aspire CLI.

```sh
aspire start
```

The AppHost:

1. Starts Postgres and Redis
2. Starts GlitchTip and waits for its health check to pass
3. Provisions admin user, org `demo`, team `demo`, project `demo`
4. Injects the project's DSN into `apiservice` and `webfrontend` as `Sentry__Dsn`
5. Starts both services

Navigate to `http://localhost:5585/weatherforecast` to generate errors.
Navigate to the GlitchTip dashboard (printed in `aspire ps`) to see them.

Override any parameter via AppHost user secrets:

```sh
dotnet user-secrets --project GlitchTipDemo.AppHost set Parameters:glitchtip-admin-email you@example.com
```
