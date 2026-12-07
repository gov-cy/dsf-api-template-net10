using Asp.Versioning;
using DsfApiTemplate.Helpers;
using DsfApiTemplate.Infrastructure;
using DsfApiTemplate.Models;
using DsfApiTemplate.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DsfApiTemplate.Controllers;

/// <summary>
/// Validation utilities. Values are sent in the request body, not in the URL, because e-mail addresses
/// and phone numbers are personal data and URLs are logged (Standard BP 4).
/// Routes: POST /api/v1/validations/email, POST /api/v1/validations/cy-mobile-number
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
[AllowAnonymous] // the backend API key still applies
[Produces("application/json")]
[Consumes("application/json")]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status422UnprocessableEntity)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
public class ValidationsController : ApiControllerBase
{
    /// <summary>Validate an e-mail address.</summary>
    [HttpPost("email")]
    [ProducesResponseType(typeof(ValidationResponse), StatusCodes.Status200OK)]
    public ActionResult<ValidationResponse> Email(ValidationRequest request)
    {
        var value = request.Value.Trim();
        var valid = value.Length is >= 6 and <= 254 && EmailValidator.IsValidEmailAddress(value, true, true);
        return valid
            ? Ok(new ValidationResponse(true, value))
            : ApiProblem(StatusCodes.Status422UnprocessableEntity, ErrorCodes.InvalidEmail, "Invalid e-mail address");
    }

    /// <summary>Validate a Cyprus mobile number (8 digits, starting with 91-99, e.g. 99123456).</summary>
    [HttpPost("cy-mobile-number")]
    [ProducesResponseType(typeof(ValidationResponse), StatusCodes.Status200OK)]
    public ActionResult<ValidationResponse> CyMobileNumber(ValidationRequest request)
    {
        var value = request.Value.Trim().Replace(" ", "");
        if (value.StartsWith("+357")) value = value[4..];
        else if (value.StartsWith("00357")) value = value[5..];

        var valid = value.Length == 8 && value.All(char.IsAsciiDigit) && value[0] == '9' && value[1] != '0';
        return valid
            ? Ok(new ValidationResponse(true, value))
            : ApiProblem(StatusCodes.Status422UnprocessableEntity, ErrorCodes.InvalidMobileNumber, "Invalid mobile number");
    }
}

/// <summary>
/// User feedback for service analytics.
/// Routes: POST /api/v1/user-feedback, POST /api/v1/user-feedback/authenticated
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
[Produces("application/json")]
[Consumes("application/json")]
[ProducesResponseType(typeof(UserFeedbackAccepted), StatusCodes.Status202Accepted)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status422UnprocessableEntity)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
public class UserFeedbackController(ICurrentCaller caller, ILogger<UserFeedbackController> logger) : ApiControllerBase
{
    /// <summary>Record anonymous feedback.</summary>
    [HttpPost]
    [AllowAnonymous]
    public ActionResult<UserFeedbackAccepted> Add(UserFeedbackRequest request,
        [FromHeader(Name = "service-id")] string? serviceId)
        => Record(request, serviceId, userRef: null);

    /// <summary>Record feedback from a signed-in user (stored with a pseudonymised user reference).</summary>
    [HttpPost("authenticated")]
    [Authorize]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public ActionResult<UserFeedbackAccepted> AddAuthenticated(UserFeedbackRequest request,
        [FromHeader(Name = "service-id")] string? serviceId)
        => Record(request, serviceId, caller.UserReference);

    private ActionResult<UserFeedbackAccepted> Record(UserFeedbackRequest request, string? serviceId, string? userRef)
    {
        if (string.IsNullOrWhiteSpace(serviceId))
        {
            return ApiProblem(StatusCodes.Status400BadRequest, ErrorCodes.ServiceIdMissing,
                "service-id header is required");
        }

        var id = Guid.NewGuid();
        // Replace with storage in the feedback database. Free-text description is not logged.
        logger.LogInformation("Feedback {FeedbackId} for service {ServiceId}: rating {Rating}, user {UserRef}, client {ClientId}",
            id, serviceId, request.Rating, userRef ?? "anonymous", caller.ClientId);

        return Accepted(new UserFeedbackAccepted(id));
    }
}

/// <summary>
/// Development aid: returns the claims of the caller's access token. Disabled unless
/// Features:IdentityEcho is true (only set this in Development).
/// Route: GET /api/v1/identity/claims
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
[Authorize]
[Produces("application/json")]
public class IdentityController(IConfiguration configuration) : ApiControllerBase
{
    [HttpGet("claims")]
    [ProducesResponseType(typeof(IdentityEchoResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public ActionResult<IdentityEchoResponse> Claims()
    {
        if (!configuration.GetValue<bool>("Features:IdentityEcho"))
        {
            return ApiProblem(StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found");
        }

        // Returned as an object (not a top-level array) so metadata can be added later (Standard §3).
        return Ok(new IdentityEchoResponse(User.Claims.Select(c => new ClaimResponse(c.Type, c.Value)).ToList()));
    }
}
