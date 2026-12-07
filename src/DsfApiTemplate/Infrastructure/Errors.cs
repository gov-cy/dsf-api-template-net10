using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace DsfApiTemplate.Infrastructure;

/// <summary>
/// Stable, documented error codes returned in the "code" member of every Problem Details response
/// (DSF API Standard §12). Consumers can rely on these; do not rename them within a major version.
/// </summary>
public static class ErrorCodes
{
    public const string BadRequest = "BAD_REQUEST";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string Unauthenticated = "UNAUTHENTICATED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string Conflict = "CONFLICT";
    public const string PreconditionFailed = "PRECONDITION_FAILED";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string UnsupportedMediaType = "UNSUPPORTED_MEDIA_TYPE";
    public const string Unprocessable = "UNPROCESSABLE";
    public const string RateLimited = "RATE_LIMITED";
    public const string InternalError = "INTERNAL_ERROR";
    public const string ServiceUnavailable = "SERVICE_UNAVAILABLE";

    public const string HttpsRequired = "HTTPS_REQUIRED";
    public const string ApiKeyMissing = "API_KEY_MISSING";
    public const string ApiKeyInvalid = "API_KEY_INVALID";
    public const string ApiKeyForbidden = "API_KEY_FORBIDDEN";
    public const string IdentifierMissing = "IDENTIFIER_MISSING";
    public const string IdempotencyKeyInvalid = "IDEMPOTENCY_KEY_INVALID";
    public const string IdempotencyKeyReused = "IDEMPOTENCY_KEY_REUSED";
    public const string InvalidEmail = "INVALID_EMAIL";
    public const string InvalidMobileNumber = "INVALID_MOBILE_NUMBER";
    public const string ServiceIdMissing = "SERVICE_ID_MISSING";

    public static string ForStatus(int status) => status switch
    {
        400 => BadRequest,
        401 => Unauthenticated,
        403 => Forbidden,
        404 => NotFound,
        405 => MethodNotAllowed,
        409 => Conflict,
        412 => PreconditionFailed,
        413 => PayloadTooLarge,
        415 => UnsupportedMediaType,
        422 => Unprocessable,
        429 => RateLimited,
        503 => ServiceUnavailable,
        _ => status >= 500 ? InternalError : BadRequest
    };
}

/// <summary>Adds the standard members (code, correlationId) to every Problem Details response.</summary>
public static class ProblemDetailsDefaults
{
    public const string TypePrefix = "urn:gov-cy:api-problem:";

    public static void Customize(ProblemDetailsContext ctx)
    {
        var pd = ctx.ProblemDetails;
        var status = pd.Status ?? ctx.HttpContext.Response.StatusCode;

        if (!pd.Extensions.ContainsKey("code"))
        {
            pd.Extensions["code"] = pd is HttpValidationProblemDetails || pd is ValidationProblemDetails
                ? ErrorCodes.ValidationFailed
                : ErrorCodes.ForStatus(status);
        }

        var code = (string)pd.Extensions["code"]!;
        if (string.IsNullOrEmpty(pd.Type) || pd.Type.StartsWith("https://tools.ietf.org", StringComparison.Ordinal))
        {
            pd.Type = TypePrefix + code.ToLowerInvariant().Replace('_', '-');
        }

        pd.Instance ??= ctx.HttpContext.Request.Path;
        pd.Extensions["correlationId"] = ctx.HttpContext.TraceIdentifier;
        pd.Extensions.Remove("traceId"); // one identifier only: correlationId
    }
}

/// <summary>Writes Problem Details from middleware (outside MVC).</summary>
public static class ProblemWriter
{
    public static async Task WriteAsync(HttpContext context, int status, string code, string title, string? detail = null)
    {
        context.Response.StatusCode = status;
        var problem = new ProblemDetails { Status = status, Title = title, Detail = detail };
        problem.Extensions["code"] = code;

        var service = context.RequestServices.GetRequiredService<IProblemDetailsService>();
        if (!await service.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem }))
        {
            ProblemDetailsDefaults.Customize(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem });
            await context.Response.WriteAsJsonAsync(problem, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
        }
    }
}

/// <summary>
/// Last-resort handler: logs the full exception, returns a generic 500 Problem Details.
/// Exception details and stack traces are NEVER returned to the caller (Standard §12).
/// </summary>
public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is BadHttpRequestException bad)
        {
            await ProblemWriter.WriteAsync(httpContext, bad.StatusCode, ErrorCodes.ForStatus(bad.StatusCode), "Invalid request");
            return true;
        }

        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
        {
            return true; // client went away; nothing to return
        }

        logger.LogError(exception, "Unhandled exception processing {Method} {Path}",
            httpContext.Request.Method, httpContext.Request.Path);

        await ProblemWriter.WriteAsync(httpContext, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
            "An unexpected error occurred",
            "Please try again later. If the problem persists, contact support quoting the correlationId.");
        return true;
    }
}

/// <summary>
/// Response for invalid requests detected by model validation (Standard §12, BP 6):
/// 400 BAD_REQUEST when the body cannot be read (e.g. invalid JSON),
/// 422 VALIDATION_FAILED when the request is well formed but fails validation.
/// </summary>
public static class ValidationResponses
{
    public static IActionResult Create(ActionContext context)
    {
        var malformed = context.ModelState.Any(e =>
            e.Key.StartsWith('$') || e.Value!.Errors.Any(x => x.Exception is not null));
        var status = malformed ? StatusCodes.Status400BadRequest : StatusCodes.Status422UnprocessableEntity;
        var code = malformed ? ErrorCodes.BadRequest : ErrorCodes.ValidationFailed;

        var factory = context.HttpContext.RequestServices
            .GetRequiredService<Microsoft.AspNetCore.Mvc.Infrastructure.ProblemDetailsFactory>();
        var pd = factory.CreateValidationProblemDetails(context.HttpContext, context.ModelState, status);
        pd.Extensions["code"] = code;
        pd.Type = ProblemDetailsDefaults.TypePrefix + code.ToLowerInvariant().Replace('_', '-');

        return new ObjectResult(pd) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}

/// <summary>Base controller with a helper for business-rule errors in the standard format.</summary>
public abstract class ApiControllerBase : ControllerBase
{
    protected ObjectResult ApiProblem(int status, string code, string title, string? detail = null)
    {
        var pd = ProblemDetailsFactory.CreateProblemDetails(HttpContext, status, title, detail: detail);
        pd.Extensions["code"] = code;
        pd.Type = ProblemDetailsDefaults.TypePrefix + code.ToLowerInvariant().Replace('_', '-');
        pd.Extensions["correlationId"] = HttpContext.TraceIdentifier;
        return new ObjectResult(pd) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}
