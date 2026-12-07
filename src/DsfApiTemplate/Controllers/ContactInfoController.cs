using Asp.Versioning;
using DsfApiTemplate.Data;
using DsfApiTemplate.Infrastructure;
using DsfApiTemplate.Models;
using DsfApiTemplate.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DsfApiTemplate.Controllers;

/// <summary>
/// Contact details of the signed-in user (personal data).
/// Shows: a "current user" singleton resource, PUT for create-or-replace (idempotent),
/// and logging of every disclosure of personal data (Standard §5).
/// Route: /api/v1/contact-info
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
[Authorize(Policy = Policies.Submission)]
[Produces("application/json")]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
public class ContactInfoController(AppDbContext db, ICurrentCaller caller, IPersonalDataAuditLogger audit)
    : ApiControllerBase
{
    /// <summary>Get the signed-in user's contact details.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(ContactInfoResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ContactInfoResponse>> Get(CancellationToken ct)
    {
        if (caller.UserReference is not { } owner) return MissingIdentifier();

        var info = await db.ContactInfo.AsNoTracking().FirstOrDefaultAsync(c => c.OwnerRef == owner, ct);
        if (info is null)
        {
            audit.DataProvided("contact-info.read", owner, "not-found");
            return ApiProblem(StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Contact details not found");
        }

        audit.DataProvided("contact-info.read", owner, "provided");
        return Ok(new ContactInfoResponse(info.Email, info.MobileTelephone, info.UpdatedAt));
    }

    /// <summary>Create or replace the signed-in user's contact details.</summary>
    /// <remarks>PUT is idempotent: repeating the same request has the same result.</remarks>
    [HttpPut]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ContactInfoResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ContactInfoResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ContactInfoResponse>> Put(ContactInfoRequest request, CancellationToken ct)
    {
        if (caller.UserReference is not { } owner) return MissingIdentifier();

        var info = await db.ContactInfo.FirstOrDefaultAsync(c => c.OwnerRef == owner, ct);
        var created = info is null;
        info ??= db.ContactInfo.Add(new ContactInfo { OwnerRef = owner }).Entity;

        info.Email = request.Email?.Trim();
        info.MobileTelephone = request.MobileTelephone?.Trim();
        info.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        audit.DataProvided("contact-info.write", owner, created ? "created" : "replaced");
        var body = new ContactInfoResponse(info.Email, info.MobileTelephone, info.UpdatedAt);
        return created
            ? CreatedAtAction(nameof(Get), new { version = HttpContext.RequestedApiVersion?.ToString() ?? "1" }, body)
            : Ok(body);
    }

    private ObjectResult MissingIdentifier() =>
        ApiProblem(StatusCodes.Status403Forbidden, ErrorCodes.IdentifierMissing,
            "User identifier missing", "The access token does not contain a user identifier.");
}
