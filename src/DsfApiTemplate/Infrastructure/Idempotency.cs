using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DsfApiTemplate.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;

namespace DsfApiTemplate.Infrastructure;

/// <summary>
/// Makes a POST safe to retry (DSF API Standard §14). If the consumer sends an Idempotency-Key header,
/// the first successful result is stored for <see cref="RetentionHours"/> hours and returned again for
/// a repeated request with the same key. Reusing a key with a different request body returns 422.
///
/// NOTE: this demo uses an in-memory cache. With more than one instance, use a distributed cache
/// (e.g. Redis) or a database table instead.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IdempotentAttribute : Attribute, IAsyncActionFilter
{
    public const string HeaderName = "Idempotency-Key";
    public int RetentionHours { get; set; } = 24;

    private sealed record Entry(string RequestHash, IActionResult Result);

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var key = http.Request.Headers[HeaderName].ToString();
        if (string.IsNullOrEmpty(key))
        {
            await next(); // header is optional
            return;
        }

        if (key.Length > 64)
        {
            context.Result = Problem(http, StatusCodes.Status400BadRequest, ErrorCodes.IdempotencyKeyInvalid,
                "Invalid Idempotency-Key", "The Idempotency-Key header must be at most 64 characters.");
            return;
        }

        var cache = http.RequestServices.GetRequiredService<IMemoryCache>();
        var caller = CurrentCaller.GetRateLimitPartition(http);
        // Include the user, so users of the same application can never receive each other's results.
        var user = http.RequestServices.GetRequiredService<ICurrentCaller>().UserReference ?? "anonymous";
        var cacheKey = $"idem:{caller}:{user}:{http.Request.Path}:{key}";
        var requestHash = Hash(JsonSerializer.Serialize(context.ActionArguments));

        if (cache.TryGetValue(cacheKey, out Entry? existing) && existing is not null)
        {
            context.Result = existing.RequestHash == requestHash
                ? existing.Result
                : Problem(http, StatusCodes.Status422UnprocessableEntity, ErrorCodes.IdempotencyKeyReused,
                    "Idempotency-Key already used", "This Idempotency-Key was already used with a different request.");
            return;
        }

        var executed = await next();
        if (executed.Exception is null && executed.Result is ObjectResult { StatusCode: >= 200 and < 300 } or CreatedAtActionResult or NoContentResult)
        {
            cache.Set(cacheKey, new Entry(requestHash, executed.Result!), TimeSpan.FromHours(RetentionHours));
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static ObjectResult Problem(HttpContext http, int status, string code, string title, string detail)
    {
        var pd = new ProblemDetails { Status = status, Title = title, Detail = detail };
        pd.Extensions["code"] = code;
        ProblemDetailsDefaults.Customize(new ProblemDetailsContext { HttpContext = http, ProblemDetails = pd });
        return new ObjectResult(pd) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}
