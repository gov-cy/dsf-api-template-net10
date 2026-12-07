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
/// Example CRUD resource. Shows: correct status codes, owner-level authorisation, UUID identifiers,
/// paging, Idempotency-Key on POST and ETag / If-Match on PUT.
/// Route: /api/v1/todo-items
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
public class TodoItemsController(AppDbContext db, ICurrentCaller caller) : ApiControllerBase
{
    /// <summary>List the signed-in user's items (paged).</summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResponse<TodoItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PagedResponse<TodoItemResponse>>> List([FromQuery] PagingQuery paging, CancellationToken ct)
    {
        if (caller.UserReference is not { } owner) return MissingIdentifier();

        var query = db.TodoItems.AsNoTracking().Where(t => t.OwnerRef == owner);
        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(t => t.Name).ThenBy(t => t.Id)
            .Skip(paging.Offset).Take(paging.Limit)
            .Select(t => TodoItemResponse.From(t))
            .ToListAsync(ct);

        var next = paging.Offset + paging.Limit < total
            ? $"{Request.Path}?offset={paging.Offset + paging.Limit}&limit={paging.Limit}"
            : null;

        return Ok(new PagedResponse<TodoItemResponse>(items, paging.Offset, paging.Limit, total, next));
    }

    /// <summary>Get one item. Returns an ETag header for use with If-Match.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(TodoItemResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TodoItemResponse>> Get(Guid id, CancellationToken ct)
    {
        if (caller.UserReference is not { } owner) return MissingIdentifier();

        // Items of other users are reported as 404 (not 403) so their existence is not disclosed.
        var item = await db.TodoItems.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.OwnerRef == owner, ct);
        if (item is null) return NotFoundProblem();

        Response.Headers.ETag = ETagFor(item);
        return Ok(TodoItemResponse.From(item));
    }

    /// <summary>Create an item. Send an Idempotency-Key header to make retries safe.</summary>
    [HttpPost]
    [Idempotent]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(TodoItemResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TodoItemResponse>> Create(TodoItemRequest request, CancellationToken ct)
    {
        if (caller.UserReference is not { } owner) return MissingIdentifier();

        var item = new TodoItem { OwnerRef = owner, Name = request.Name.Trim(), IsComplete = request.IsComplete };
        db.TodoItems.Add(item);
        await db.SaveChangesAsync(ct);

        Response.Headers.ETag = ETagFor(item);
        return CreatedAtAction(nameof(Get), new { id = item.Id, version = RequestedVersion() }, TodoItemResponse.From(item));
    }

    /// <summary>Replace an item. Send If-Match with the ETag from GET to avoid overwriting someone else's change.</summary>
    [HttpPut("{id:guid}")]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(TodoItemResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    public async Task<ActionResult<TodoItemResponse>> Replace(Guid id, TodoItemRequest request,
        [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken ct)
    {
        if (caller.UserReference is not { } owner) return MissingIdentifier();

        var item = await db.TodoItems.FirstOrDefaultAsync(t => t.Id == id && t.OwnerRef == owner, ct);
        if (item is null) return NotFoundProblem();

        if (!string.IsNullOrEmpty(ifMatch) && ifMatch != "*" && !ifMatch.Split(',').Select(v => v.Trim()).Contains(ETagFor(item)))
        {
            return ApiProblem(StatusCodes.Status412PreconditionFailed, ErrorCodes.PreconditionFailed,
                "The item has changed", "Get the item again and repeat the update with the new ETag.");
        }

        item.Name = request.Name.Trim();
        item.IsComplete = request.IsComplete;
        item.Version++;
        await db.SaveChangesAsync(ct);

        Response.Headers.ETag = ETagFor(item);
        return Ok(TodoItemResponse.From(item));
    }

    /// <summary>Delete an item.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (caller.UserReference is not { } owner) return MissingIdentifier();

        var item = await db.TodoItems.FirstOrDefaultAsync(t => t.Id == id && t.OwnerRef == owner, ct);
        if (item is null) return NotFoundProblem();

        db.TodoItems.Remove(item);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private static string ETagFor(TodoItem item) => $"\"{item.Version}\"";

    private string RequestedVersion() => HttpContext.RequestedApiVersion?.ToString() ?? "1";

    private ObjectResult NotFoundProblem() =>
        ApiProblem(StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Item not found");

    private ObjectResult MissingIdentifier() =>
        ApiProblem(StatusCodes.Status403Forbidden, ErrorCodes.IdentifierMissing,
            "User identifier missing", "The access token does not contain a user identifier.");
}
