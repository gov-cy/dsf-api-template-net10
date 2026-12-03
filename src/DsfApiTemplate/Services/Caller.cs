using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using DsfApiTemplate.Infrastructure;
using Microsoft.Extensions.Options;

namespace DsfApiTemplate.Services;

public static class Policies
{
    /// <summary>Requires an authenticated CY Login user with the configured scope (default dsf.submission).</summary>
    public const string Submission = "submission_access";
}

public static class ScopeHelper
{
    /// <summary>Handles both "scope": "a b c" and multiple "scope" claims.</summary>
    public static bool HasScope(ClaimsPrincipal user, string scope) =>
        user.FindAll("scope").Concat(user.FindAll("scp"))
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(scope, StringComparer.Ordinal);
}

/// <summary>Information about the calling application and user.</summary>
public interface ICurrentCaller
{
    /// <summary>
    /// The CY Login unique identifier of the signed-in user (string: Cyprus and eIDAS identifiers have
    /// different formats, so never parse it as a number). Null if not present.
    /// </summary>
    string? UserIdentifier { get; }

    /// <summary>Pseudonymised user reference, safe to store as an owner key and to write to logs.</summary>
    string? UserReference { get; }

    /// <summary>Consuming application (API key client, or token client_id/azp).</summary>
    string ClientId { get; }
}

public sealed class CurrentCaller(IHttpContextAccessor accessor, IPseudonymiser pseudonymiser) : ICurrentCaller
{
    private HttpContext Http => accessor.HttpContext ?? throw new InvalidOperationException("No HTTP context.");

    public string? UserIdentifier =>
        Http.User.FindFirst("unique_identifier")?.Value ?? Http.User.FindFirst("sub")?.Value;

    public string? UserReference => UserIdentifier is { } id ? pseudonymiser.Pseudonymise(id) : null;

    public string ClientId => GetClientId(Http) ?? "unknown";

    private static string? GetClientId(HttpContext ctx) =>
        ctx.Items[ApiKeyMiddleware.ClientIdItem] as string
        ?? ctx.User.FindFirst("client_id")?.Value
        ?? ctx.User.FindFirst("azp")?.Value;

    /// <summary>Partition key for rate limiting and idempotency: the consumer, falling back to the IP address.</summary>
    public static string GetRateLimitPartition(HttpContext ctx) =>
        GetClientId(ctx) is { } client
            ? "client:" + client
            : "ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown");
}

public interface IPseudonymiser
{
    string Pseudonymise(string value);
}

/// <summary>
/// HMAC-SHA256 with a secret key. Unlike a plain SHA-256 of a Civil ID (which can be reversed by trying
/// all possible IDs), the result cannot be reversed without the key.
/// </summary>
public sealed class HmacPseudonymiser : IPseudonymiser
{
    private readonly byte[] _key;

    public HmacPseudonymiser(IOptions<SecurityOptions> options, IHostEnvironment env, ILogger<HmacPseudonymiser> logger)
    {
        var configured = options.Value.PseudonymisationKey;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            _key = Encoding.UTF8.GetBytes(configured);
        }
        else if (env.IsDevelopment())
        {
            _key = RandomNumberGenerator.GetBytes(32);
            logger.LogWarning("Security:PseudonymisationKey is not set; using a temporary key (development only).");
        }
        else
        {
            throw new InvalidOperationException(
                "Security:PseudonymisationKey must be provided (from a secrets manager) outside Development.");
        }
    }

    public string Pseudonymise(string value) =>
        Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

/// <summary>Records who received personal data (DSF API Standard §5, GDPR).</summary>
public interface IPersonalDataAuditLogger
{
    void DataProvided(string operation, string? subjectReference, string outcome);
}

public sealed class PersonalDataAuditLogger(ICurrentCaller caller, IHttpContextAccessor accessor, ILoggerFactory loggerFactory)
    : IPersonalDataAuditLogger
{
    // A dedicated category so these entries can be routed to protected, retained storage.
    private readonly ILogger _audit = loggerFactory.CreateLogger("Audit.PersonalData");

    public void DataProvided(string operation, string? subjectReference, string outcome)
    {
        // No personal data or tokens in the log: only pseudonymised references.
        _audit.LogInformation(
            "PersonalDataAccess {Operation} subject={SubjectRef} client={ClientId} user={UserRef} outcome={Outcome} correlationId={CorrelationId} at={TimestampUtc}",
            operation, subjectReference, caller.ClientId, caller.UserReference, outcome,
            accessor.HttpContext?.TraceIdentifier, DateTime.UtcNow.ToString("O"));
    }
}
