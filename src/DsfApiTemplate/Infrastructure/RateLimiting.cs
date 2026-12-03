using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace DsfApiTemplate.Infrastructure;

// ===========================================================================
// Rate limiting (Standard §13)
// Reads the original template's configuration ("ClientRateLimiting" and "ClientRateLimitPolicies",
// the AspNetCoreRateLimit format), so existing settings keep working, but:
//  - it is actually switched on (the original never called the middleware);
//  - rejected requests get 429 + Retry-After and a Problem Details body with correlationId.
// Counters are in memory: with several instances, use the limits of the gateway (CY Connect) or a shared store.
// ===========================================================================

public sealed class ClientRateLimitingOptions
{
    public const string Section = "ClientRateLimiting";

    /// <summary>Apply endpoint-specific rules ("get:/api/v1/todo-items"); when false only "*" rules apply.</summary>
    public bool EnableEndpointRateLimiting { get; set; }

    /// <summary>Header that identifies the client (its value is the client id). Default: client-key.</summary>
    public string ClientIdHeader { get; set; } = "client-key";

    public int HttpStatusCode { get; set; } = StatusCodes.Status429TooManyRequests;

    /// <summary>Endpoints never limited, e.g. "get:/api/license", "*:/api/status".</summary>
    public List<string> EndpointWhitelist { get; set; } = [];

    /// <summary>Client ids (header values) never limited.</summary>
    public List<string> ClientWhitelist { get; set; } = [];

    public List<RateLimitRule> GeneralRules { get; set; } = [];
}

public sealed class ClientRateLimitPolicies
{
    public const string Section = "ClientRateLimitPolicies";
    public List<ClientRateLimitPolicy> ClientRules { get; set; } = [];
}

public sealed class ClientRateLimitPolicy
{
    /// <summary>Value of the client id header this policy applies to.</summary>
    public string ClientId { get; set; } = "";
    public List<RateLimitRule> Rules { get; set; } = [];
}

public sealed class RateLimitRule
{
    /// <summary>"*" for all endpoints, or "verb:/path" ("*:/path" for any verb).</summary>
    public string Endpoint { get; set; } = "*";

    /// <summary>Window length: number + unit s, m, h or d, e.g. "1s", "15m", "12h", "1d".</summary>
    public string Period { get; set; } = "1m";

    public long Limit { get; set; }
}

public sealed class ClientRateLimitMiddleware(
    RequestDelegate next,
    IOptionsMonitor<ClientRateLimitingOptions> options,
    IOptionsMonitor<ClientRateLimitPolicies> policies,
    ILogger<ClientRateLimitMiddleware> logger)
{
    private sealed class Counter
    {
        public DateTimeOffset WindowStart;
        public long Count;
    }

    // One instance per application (middleware is a singleton).
    private readonly ConcurrentDictionary<string, Counter> Counters = new();

    public async Task InvokeAsync(HttpContext context)
    {
        var opts = options.CurrentValue;
        var request = context.Request;

        if (HealthCheckPaths.IsHealthCheck(request.Path) || IsWhitelisted(opts.EndpointWhitelist, request))
        {
            await next(context);
            return;
        }

        var clientId = request.Headers[opts.ClientIdHeader].ToString();
        if (string.IsNullOrEmpty(clientId))
        {
            clientId = "anon:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        }
        else if (opts.ClientWhitelist.Contains(clientId))
        {
            await next(context);
            return;
        }

        var clientRules = policies.CurrentValue.ClientRules.FirstOrDefault(p => p.ClientId == clientId)?.Rules;
        var rules = (clientRules is { Count: > 0 } ? clientRules : opts.GeneralRules)
            .Where(r => r.Limit > 0 && Applies(r, request, opts.EnableEndpointRateLimiting));

        var now = DateTimeOffset.UtcNow;
        foreach (var rule in rules)
        {
            var period = ParsePeriod(rule.Period);
            var key = $"{clientId}|{rule.Endpoint}|{rule.Period}";
            var counter = Counters.GetOrAdd(key, _ => new Counter { WindowStart = now });

            long count;
            DateTimeOffset windowStart;
            lock (counter)
            {
                if (now - counter.WindowStart >= period)
                {
                    counter.WindowStart = now;
                    counter.Count = 0;
                }
                count = ++counter.Count;
                windowStart = counter.WindowStart;
            }

            if (count > rule.Limit)
            {
                var retryAfter = Math.Max(1, (int)Math.Ceiling((windowStart + period - now).TotalSeconds));
                logger.LogWarning("Rate limit {Limit} per {Period} exceeded on {Path}", rule.Limit, rule.Period, request.Path);
                context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
                await ProblemWriter.WriteAsync(context, opts.HttpStatusCode, ErrorCodes.RateLimited, "Too many requests",
                    $"Rate limit of {rule.Limit} requests per {rule.Period} exceeded. Retry after {retryAfter} seconds.");
                return;
            }
        }

        await next(context);
    }

    private static bool Applies(RateLimitRule rule, HttpRequest request, bool endpointRules) =>
        rule.Endpoint == "*" || (endpointRules && Matches(rule.Endpoint, request));

    private static bool IsWhitelisted(IEnumerable<string> whitelist, HttpRequest request) =>
        whitelist.Any(e => Matches(e, request));

    /// <summary>Matches "verb:/path" (verb may be "*"); path is a prefix match on whole segments.</summary>
    private static bool Matches(string endpoint, HttpRequest request)
    {
        var parts = endpoint.Split(':', 2);
        if (parts.Length != 2) return false;
        var verbOk = parts[0] == "*" || string.Equals(parts[0], request.Method, StringComparison.OrdinalIgnoreCase);
        var path = parts[1].StartsWith('/') ? parts[1] : "/" + parts[1];
        return verbOk && request.Path.StartsWithSegments(path, StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan ParsePeriod(string period)
    {
        if (string.IsNullOrWhiteSpace(period) || period.Length < 2) return TimeSpan.FromMinutes(1);
        var unit = char.ToLowerInvariant(period[^1]);
        if (!double.TryParse(period[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0)
            return TimeSpan.FromMinutes(1);
        return unit switch
        {
            's' => TimeSpan.FromSeconds(value),
            'm' => TimeSpan.FromMinutes(value),
            'h' => TimeSpan.FromHours(value),
            'd' => TimeSpan.FromDays(value),
            _ => TimeSpan.FromMinutes(1)
        };
    }
}
