// GlitchTip AppHost provisioning.
// Single-responsibility decomposition, written as a spike for future Aspire integration packages.
//
// Design notes:
//   - GlitchTip v6 replaced /api/0/auth/* with django-allauth headless (browser mode).
//     Auth flow: GET /_allauth/browser/v1/auth/session (→ csrftoken cookie)
//               → POST /_allauth/browser/v1/auth/signup (first run, returns session + rotates CSRF)
//               → fallback POST /_allauth/browser/v1/auth/login (user already exists, rotates CSRF)
//               → POST /api/0/api-tokens/ with UPDATED csrftoken (→ Bearer token for API calls)
//   - CSRF rotation: Django rotates csrftoken after successful signup OR login.
//     CookieContainer auto-updates, so GetCsrfToken() always returns the current value.
//   - Idempotency: org 403 / team 500 / project silently auto-increments slug on duplicate.
//     Check-before-create strategy used for all three resources.
//   - DSN host rewriting: GLITCHTIP_DOMAIN is the internal Docker URL; the DSN must be
//     rewritten to the host-mapped URL so .NET services (running on the host) can reach it.

using Microsoft.Extensions.Diagnostics.HealthChecks;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

// Probes /api/0/ which returns {"version":"0",...} when GlitchTip is ready.
// /api/0/_health/ does not exist in GlitchTip v6.
internal sealed class GlitchTipHealthCheck(Func<string?> urlFactory) : IHealthCheck
{
    private static readonly HttpClient _http = new();

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct)
    {
        var url = urlFactory();
        if (url is null)
            return HealthCheckResult.Unhealthy("URL not yet allocated");
        try
        {
            var response = await _http.GetAsync(url.TrimEnd('/') + "/api/0/", ct);
            return response.IsSuccessStatusCode
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy($"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy(ex.Message);
        }
    }
}

// Manages allauth headless session auth and exchanges it for a GlitchTip API token.
// One instance per provisioning run; not thread-safe (owns a CookieContainer).
internal sealed class GlitchTipAuthClient : IDisposable
{
    private static readonly string[] _apiTokenScopes =
    [
        "org:admin", "org:read", "org:write",
        "team:read", "team:write",
        "project:read", "project:write",
        "event:read", "event:write",
        "member:read"
    ];

    private readonly HttpClient _http;
    private readonly CookieContainer _cookies;
    private readonly Uri _baseUri;

    public GlitchTipAuthClient(string baseUrl)
    {
        _baseUri = new Uri(baseUrl.TrimEnd('/') + "/");
        _cookies = new CookieContainer();
        _http = new HttpClient(new HttpClientHandler { CookieContainer = _cookies, UseCookies = true })
        {
            BaseAddress = _baseUri
        };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    // Returns a Bearer token on success, null on failure.
    public async Task<string?> GetApiTokenAsync(string email, string password, CancellationToken ct)
    {
        Console.Error.WriteLine($"[GlitchTip] Auth: initializing CSRF...");
        if (!await InitCsrfAsync(ct))
        {
            Console.Error.WriteLine("[GlitchTip] Auth: FAILED to get CSRF token");
            return null;
        }
        Console.Error.WriteLine($"[GlitchTip] Auth: CSRF obtained: {GetCsrfToken()?[..8]}...");

        Console.Error.WriteLine("[GlitchTip] Auth: establishing session...");
        if (!await EnsureSessionAsync(email, password, ct))
        {
            Console.Error.WriteLine("[GlitchTip] Auth: FAILED to establish session");
            return null;
        }
        Console.Error.WriteLine($"[GlitchTip] Auth: session established, CSRF now: {GetCsrfToken()?[..8]}...");

        Console.Error.WriteLine("[GlitchTip] Auth: creating API token...");
        var token = await CreateApiTokenAsync(ct);
        if (token is null)
            Console.Error.WriteLine("[GlitchTip] Auth: FAILED to create API token");
        else
            Console.Error.WriteLine($"[GlitchTip] Auth: API token created: {token[..8]}...");
        return token;
    }

    // GETs the allauth session endpoint, which sets the csrftoken cookie.
    private async Task<bool> InitCsrfAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync("_allauth/browser/v1/auth/session", ct);
            Console.Error.WriteLine($"[GlitchTip] Auth: GET session → {(int)resp.StatusCode}");
            return GetCsrfToken() is not null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GlitchTip] Auth: GET session exception: {ex.Message}");
            return false;
        }
    }

    // Attempts signup (first run). Falls back to login when the account already exists.
    // IMPORTANT: Django rotates csrftoken after successful signup or login.
    // The CookieContainer is updated automatically; GetCsrfToken() reflects the new value.
    private async Task<bool> EnsureSessionAsync(string email, string password, CancellationToken ct)
    {
        var csrf = GetCsrfToken();
        if (csrf is null) return false;

        using var signupResp = await PostAllauthAsync(
            "_allauth/browser/v1/auth/signup", new { email, password }, csrf, ct);
        Console.Error.WriteLine($"[GlitchTip] Auth: POST signup → {(int)signupResp.StatusCode}");
        if (signupResp.IsSuccessStatusCode) return true;

        // After failed signup, CSRF is NOT rotated. Use same CSRF for login.
        // After successful login, CSRF IS rotated. CookieContainer auto-updates.
        using var loginResp = await PostAllauthAsync(
            "_allauth/browser/v1/auth/login", new { email, password }, csrf, ct);
        Console.Error.WriteLine($"[GlitchTip] Auth: POST login → {(int)loginResp.StatusCode}");
        if (!loginResp.IsSuccessStatusCode)
        {
            var body = await loginResp.Content.ReadAsStringAsync(ct);
            Console.Error.WriteLine($"[GlitchTip] Auth: login failed body: {body[..Math.Min(200, body.Length)]}");
        }
        return loginResp.IsSuccessStatusCode;
    }

    // Creates a scoped API token via the session-authenticated endpoint.
    private async Task<string?> CreateApiTokenAsync(CancellationToken ct)
    {
        var csrf = GetCsrfToken();
        Console.Error.WriteLine($"[GlitchTip] Auth: CSRF for token creation: {csrf?[..8]}...");
        if (csrf is null) return null;

        using var req = new HttpRequestMessage(HttpMethod.Post, "api/0/api-tokens/");
        req.Headers.Add("X-CSRFToken", csrf);
        req.Content = JsonContent.Create(new { label = "aspire-provisioner", scopes = _apiTokenScopes });

        using var resp = await _http.SendAsync(req, ct);
        Console.Error.WriteLine($"[GlitchTip] Auth: POST api-tokens → {(int)resp.StatusCode}");
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            Console.Error.WriteLine($"[GlitchTip] Auth: api-tokens failed: {body[..Math.Min(200, body.Length)]}");
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("token").GetString();
    }

    private async Task<HttpResponseMessage> PostAllauthAsync(
        string path, object body, string csrf, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Headers.Add("X-CSRFToken", csrf);
        req.Content = JsonContent.Create(body);
        return await _http.SendAsync(req, ct);
    }

    private string? GetCsrfToken() => _cookies.GetCookies(_baseUri)["csrftoken"]?.Value;

    public void Dispose() => _http.Dispose();
}

// Performs idempotent CRUD against the GlitchTip REST API using a Bearer token.
// Check-before-create strategy: prevents duplicate resources regardless of the API's
// inconsistent conflict handling (org → 403, team → 500, project → auto-increments slug).
internal sealed class GlitchTipApiClient(string baseUrl, string bearerToken)
{
    private readonly HttpClient _http = new();
    private readonly string _base = baseUrl.TrimEnd('/');

    public async Task<string?> EnsureOrganizationAsync(string name, string slug, CancellationToken ct)
    {
        using var get = await SendAsync(HttpMethod.Get, $"/api/0/organizations/{slug}/", ct: ct);
        Console.Error.WriteLine($"[GlitchTip] API: GET org/{slug} → {(int)get.StatusCode}");
        if (get.IsSuccessStatusCode) return slug;

        using var create = await SendAsync(HttpMethod.Post, "/api/0/organizations/",
            new { name, slug }, ct);
        Console.Error.WriteLine($"[GlitchTip] API: POST org → {(int)create.StatusCode}");
        return create.IsSuccessStatusCode ? await ReadSlugAsync(create, ct) : null;
    }

    public async Task<string?> EnsureTeamAsync(string orgSlug, string name, string slug, CancellationToken ct)
    {
        using var list = await SendAsync(HttpMethod.Get, $"/api/0/organizations/{orgSlug}/teams/", ct: ct);
        Console.Error.WriteLine($"[GlitchTip] API: GET org/{orgSlug}/teams → {(int)list.StatusCode}");
        if (list.IsSuccessStatusCode && await ContainsSlugAsync(list, slug, ct))
            return slug;

        using var create = await SendAsync(HttpMethod.Post, $"/api/0/organizations/{orgSlug}/teams/",
            new { name, slug }, ct);
        Console.Error.WriteLine($"[GlitchTip] API: POST org/{orgSlug}/teams → {(int)create.StatusCode}");
        return create.IsSuccessStatusCode ? await ReadSlugAsync(create, ct) : null;
    }

    public async Task<string?> EnsureProjectAsync(
        string orgSlug, string teamSlug, string name, string slug, CancellationToken ct)
    {
        using var list = await SendAsync(HttpMethod.Get, "/api/0/projects/", ct: ct);
        Console.Error.WriteLine($"[GlitchTip] API: GET projects → {(int)list.StatusCode}");
        if (list.IsSuccessStatusCode)
        {
            using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync(ct));
            foreach (var proj in doc.RootElement.EnumerateArray())
            {
                if (proj.TryGetProperty("slug", out var s) && s.GetString() == slug &&
                    proj.TryGetProperty("organization", out var org) &&
                    org.TryGetProperty("slug", out var os) && os.GetString() == orgSlug)
                {
                    Console.Error.WriteLine($"[GlitchTip] API: project {slug} already exists in {orgSlug}");
                    return slug;
                }
            }
        }

        using var create = await SendAsync(HttpMethod.Post, $"/api/0/teams/{orgSlug}/{teamSlug}/projects/",
            new { name, platform = "dotnet" }, ct);
        Console.Error.WriteLine($"[GlitchTip] API: POST team/{teamSlug}/projects → {(int)create.StatusCode}");
        return create.IsSuccessStatusCode ? await ReadSlugAsync(create, ct) : null;
    }

    public async Task<string?> GetDsnAsync(string orgSlug, string projectSlug, CancellationToken ct)
    {
        using var resp = await SendAsync(HttpMethod.Get,
            $"/api/0/projects/{orgSlug}/{projectSlug}/keys/", ct: ct);
        Console.Error.WriteLine($"[GlitchTip] API: GET project/{projectSlug}/keys → {(int)resp.StatusCode}");
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var arr = doc.RootElement;
        return arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0
            ? arr[0].GetProperty("dsn").GetProperty("public").GetString()
            : null;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        var req = new HttpRequestMessage(method, _base + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await _http.SendAsync(req, ct);
    }

    private static async Task<string?> ReadSlugAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("slug", out var v) ? v.GetString() : null;
    }

    private static async Task<bool> ContainsSlugAsync(
        HttpResponseMessage resp, string slug, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("slug", out var v) && v.GetString() == slug)
                return true;
        }
        return false;
    }
}

// Orchestrates auth + API provisioning. Returns the project DSN rewritten to the external URL.
// Takes IResourceBuilder<ParameterResource> so that Aspire configuration/secrets override defaults.
internal static class GlitchTipProvisioner
{
    public static async Task<string?> ProvisionAsync(
        string baseUrl,
        IResourceBuilder<ParameterResource> adminEmail,
        IResourceBuilder<ParameterResource> adminPassword,
        IResourceBuilder<ParameterResource> orgName,
        IResourceBuilder<ParameterResource> projectName,
        CancellationToken ct)
    {
        Console.Error.WriteLine($"[GlitchTip] Provisioner: starting (baseUrl={baseUrl})");

        var email = await adminEmail.Resource.GetValueAsync(ct) ?? adminEmail.Resource.Default?.GetDefaultValue();
        var password = await adminPassword.Resource.GetValueAsync(ct) ?? adminPassword.Resource.Default?.GetDefaultValue();
        var org_ = await orgName.Resource.GetValueAsync(ct) ?? orgName.Resource.Default?.GetDefaultValue();
        var proj_ = await projectName.Resource.GetValueAsync(ct) ?? projectName.Resource.Default?.GetDefaultValue();
        Console.Error.WriteLine($"[GlitchTip] Provisioner: email={email}, org={org_}, project={proj_}");
        if (email is null || password is null || org_ is null || proj_ is null) return null;

        using var auth = new GlitchTipAuthClient(baseUrl);
        var token = await auth.GetApiTokenAsync(email, password, ct);
        if (token is null)
        {
            Console.Error.WriteLine("[GlitchTip] Provisioner: FAILED - could not get API token");
            return null;
        }

        var api = new GlitchTipApiClient(baseUrl, token);
        var orgSlug = ToSlug(org_);
        var projSlug = ToSlug(proj_);

        var org = await api.EnsureOrganizationAsync(org_, orgSlug, ct);
        if (org is null)
        {
            Console.Error.WriteLine("[GlitchTip] Provisioner: FAILED - could not ensure org");
            return null;
        }
        Console.Error.WriteLine($"[GlitchTip] Provisioner: org={org}");

        var team = await api.EnsureTeamAsync(org, org_, orgSlug, ct);
        if (team is null)
        {
            Console.Error.WriteLine("[GlitchTip] Provisioner: FAILED - could not ensure team");
            return null;
        }
        Console.Error.WriteLine($"[GlitchTip] Provisioner: team={team}");

        var project = await api.EnsureProjectAsync(org, team, proj_, projSlug, ct);
        if (project is null)
        {
            Console.Error.WriteLine("[GlitchTip] Provisioner: FAILED - could not ensure project");
            return null;
        }
        Console.Error.WriteLine($"[GlitchTip] Provisioner: project={project}");

        var dsn = await api.GetDsnAsync(org, project, ct);
        if (dsn is null)
        {
            Console.Error.WriteLine("[GlitchTip] Provisioner: FAILED - could not get DSN");
            return null;
        }

        var rewritten = RewriteDsnHost(dsn, baseUrl);
        Console.Error.WriteLine($"[GlitchTip] Provisioner: DSN={dsn}");
        Console.Error.WriteLine($"[GlitchTip] Provisioner: rewritten DSN={rewritten}");
        return rewritten;
    }

    // The DSN from GlitchTip embeds GLITCHTIP_DOMAIN (the container's internal URL).
    // Host-process services need the externally mapped URL instead.
    private static string RewriteDsnHost(string dsn, string externalBaseUrl)
    {
        var dsnUri = new Uri(dsn);
        var ext = new Uri(externalBaseUrl);
        return new UriBuilder(dsnUri) { Scheme = ext.Scheme, Host = ext.Host, Port = ext.Port }
            .Uri.ToString();
    }

    private static string ToSlug(string name) =>
        name.ToLowerInvariant().Replace(' ', '-');
}
