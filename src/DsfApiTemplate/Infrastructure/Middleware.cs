using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace DsfApiTemplate.Infrastructure;

public static class HealthCheckPaths
{
    public const string Health = "/healthcheck";
    public static bool IsHealthCheck(PathString path) =>
        path.StartsWithSegments(Health, StringComparison.OrdinalIgnoreCase);
}

// ===========================================================================
// CY Connect switches (appsettings "CyConnect" section)
// ===========================================================================

/// <summary>
/// Turns the CY Connect-specific requirements on or off. A feature is active only when
/// <see cref="Enabled"/> AND its own switch are true.
/// </summary>
public sealed class CyConnectOptions
{
    public const string Section = "CyConnect";

    /// <summary>Master switch: the API is published through CY Connect.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Read, create and return the X-CorrelationID header (CY Connect "Headers section").</summary>
    public bool CorrelationIdHeader { get; set; } = true;

    /// <summary>Name of the correlation header used by CY Connect.</summary>
    public string CorrelationIdHeaderName { get; set; } = "X-CorrelationID";

    /// <summary>Lower-case, hyphenated resource paths, e.g. /api/v1/todo-items (CY Connect "URI Naming Conventions").</summary>
    public bool KebabCaseRoutes { get; set; } = true;

    /// <summary>Generate the OpenAPI document as version 3.0 (CY Connect requires OpenAPI 3.0.1).</summary>
    public bool OpenApi30 { get; set; } = true;

    /// <summary>Document X-CorrelationID on every response and WWW-Authenticate on 401 (CY Connect "Headers section").</summary>
    public bool OpenApiHeaders { get; set; } = true;

    /// <summary>
    /// IP addresses of the CY Connect gateway / reverse proxy. X-Forwarded-For and X-Forwarded-Proto are trusted
    /// only from these addresses (needed when TLS ends at the gateway).
    /// </summary>
    public List<string> GatewayProxies { get; set; } = [];

    public bool UseCorrelationIdHeader => Enabled && CorrelationIdHeader;
    public bool UseKebabCaseRoutes => Enabled && KebabCaseRoutes;
    public bool UseOpenApi30 => Enabled && OpenApi30;
    public bool UseOpenApiHeaders => Enabled && OpenApiHeaders;
}

// ===========================================================================
// Correlation ID (Standard §15)
// ===========================================================================

/// <summary>
/// Gives every request a correlation ID, used as HttpContext.TraceIdentifier, in the logging scope and in
/// Problem Details. When the CY Connect switch is on, the ID is also read from and returned in X-CorrelationID.
/// </summary>
public sealed partial class CorrelationIdMiddleware(
    RequestDelegate next, IOptions<CyConnectOptions> cyConnect, ILogger<CorrelationIdMiddleware> logger)
{
    [GeneratedRegex("^[A-Za-z0-9._:-]{1,64}$")]
    private static partial Regex SafeId();

    public async Task InvokeAsync(HttpContext context)
    {
        var options = cyConnect.Value;
        var correlationId = Guid.NewGuid().ToString();

        if (options.UseCorrelationIdHeader)
        {
            var headerName = options.CorrelationIdHeaderName;
            var incoming = context.Request.Headers[headerName].ToString();
            if (!string.IsNullOrEmpty(incoming) && SafeId().IsMatch(incoming))
            {
                correlationId = incoming;
            }

            var id = correlationId;
            context.Response.OnStarting(() =>
            {
                context.Response.Headers[headerName] = id;
                return Task.CompletedTask;
            });
        }

        context.TraceIdentifier = correlationId;

        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
        {
            await next(context);
        }
    }
}

/// <summary>Passes the correlation ID on to downstream HTTP calls when the CY Connect header is in use.</summary>
public sealed class CorrelationIdPropagationHandler(IHttpContextAccessor accessor, IOptions<CyConnectOptions> cyConnect)
    : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var options = cyConnect.Value;
        var id = accessor.HttpContext?.TraceIdentifier;
        if (options.UseCorrelationIdHeader && !string.IsNullOrEmpty(id)
            && !request.Headers.Contains(options.CorrelationIdHeaderName))
        {
            request.Headers.Add(options.CorrelationIdHeaderName, id);
        }
        return base.SendAsync(request, cancellationToken);
    }
}

// ===========================================================================
// HTTPS and security headers (Standard §2)
// ===========================================================================

public sealed class SecurityOptions
{
    public const string Section = "Security";

    /// <summary>Reject plain HTTP requests (Standard §2). Keep true in every environment.</summary>
    public bool RequireHttps { get; set; } = true;

    /// <summary>Secret key used to pseudonymise identifiers (HMAC). Provide via a secrets manager.</summary>
    public string? PseudonymisationKey { get; set; }
}

/// <summary>Rejects plain HTTP with 400 instead of redirecting, so credentials are never accepted over HTTP.</summary>
public sealed class HttpsOnlyMiddleware(RequestDelegate next, IOptions<SecurityOptions> options)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (options.Value.RequireHttps && !context.Request.IsHttps && !HealthCheckPaths.IsHealthCheck(context.Request.Path))
        {
            await ProblemWriter.WriteAsync(context, StatusCodes.Status400BadRequest, ErrorCodes.HttpsRequired,
                "HTTPS required", "This API only accepts requests over HTTPS.");
            return;
        }
        await next(context);
    }
}

public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var h = context.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            if (!h.ContainsKey("Cache-Control")) h.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        return next(context);
    }
}

// ===========================================================================
// API keys (Standard §6, internal API option)
// Configuration keeps the original template's shape:
//   "ApiKeys": { "client-keys": [ "<key>", ... ] }
//   "ApiKeyAuthorizations": { "<key>": [ "*" | "api/v1/todo-items", ... ] }
// ===========================================================================

public sealed class ApiKeySettings
{
    public const string Section = "ApiKeySettings";

    /// <summary>Require the API key header. Set false for APIs protected only by OAuth 2.0 (e.g. through CY Connect).</summary>
    public bool Enabled { get; set; } = true;

    public string HeaderName { get; set; } = "client-key";
}

/// <summary>
/// Validates the API key against "ApiKeys:client-keys" and its permissions against "ApiKeyAuthorizations".
/// Missing/invalid key => 401, key not allowed for the path => 403, always as Problem Details.
/// Keys are compared in constant time and never written to logs (a short fingerprint is used instead).
/// </summary>
public sealed class ApiKeyMiddleware(
    RequestDelegate next, IOptionsMonitor<ApiKeySettings> settings, IConfiguration configuration, ILogger<ApiKeyMiddleware> logger)
{
    public const string ClientIdItem = "ApiKeyClientId";

    public async Task InvokeAsync(HttpContext context)
    {
        var opts = settings.CurrentValue;
        var path = context.Request.Path;

        if (!opts.Enabled || HealthCheckPaths.IsHealthCheck(path) || path.StartsWithSegments("/swagger"))
        {
            await next(context);
            return;
        }

        var key = context.Request.Headers[opts.HeaderName].ToString();
        if (string.IsNullOrEmpty(key))
        {
            context.Response.Headers.WWWAuthenticate = $"ApiKey header=\"{opts.HeaderName}\"";
            await ProblemWriter.WriteAsync(context, StatusCodes.Status401Unauthorized, ErrorCodes.ApiKeyMissing,
                "API key missing", $"Send the API key in the '{opts.HeaderName}' header.");
            return;
        }

        var validKeys = configuration.GetSection("ApiKeys:client-keys").Get<List<string>>() ?? [];
        var matchedKey = validKeys.FirstOrDefault(k => FixedTimeEquals(k, key));
        var fingerprint = Fingerprint(key);

        if (matchedKey is null)
        {
            logger.LogWarning("Rejected request with an invalid API key ({KeyFingerprint}) for {Path}", fingerprint, path);
            context.Response.Headers.WWWAuthenticate = $"ApiKey header=\"{opts.HeaderName}\"";
            await ProblemWriter.WriteAsync(context, StatusCodes.Status401Unauthorized, ErrorCodes.ApiKeyInvalid,
                "Invalid API key");
            return;
        }

        var allowed = configuration.GetSection($"ApiKeyAuthorizations:{matchedKey}").Get<List<string>>() ?? [];
        if (!IsAllowed(allowed, path))
        {
            logger.LogWarning("API key {KeyFingerprint} is not allowed to call {Path}", fingerprint, path);
            await ProblemWriter.WriteAsync(context, StatusCodes.Status403Forbidden, ErrorCodes.ApiKeyForbidden,
                "Not allowed", "This API key is not allowed to call this endpoint.");
            return;
        }

        context.Items[ClientIdItem] = "key-" + fingerprint;
        await next(context);
    }

    /// <summary>Entries may be written with or without a leading slash, e.g. "api/v1/todo-items".</summary>
    private static bool IsAllowed(IEnumerable<string> allowed, PathString path) =>
        allowed.Any(e =>
        {
            if (e == "*") return true;
            var prefix = e.StartsWith('/') ? e : "/" + e;
            return path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase);
        });

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    /// <summary>First 12 hex characters of the key's SHA-256: identifies a key in logs without revealing it.</summary>
    public static string Fingerprint(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
}

/// <summary>Turns "TodoItems" into "todo-items" for [controller] route tokens (CY Connect URI naming).</summary>
public sealed partial class KebabCaseParameterTransformer : IOutboundParameterTransformer
{
    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex Boundary();

    public string? TransformOutbound(object? value) =>
        value is null ? null : Boundary().Replace(value.ToString()!, "$1-$2").ToLowerInvariant();
}
