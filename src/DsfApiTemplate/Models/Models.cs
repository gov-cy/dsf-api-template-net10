using System.ComponentModel.DataAnnotations;

namespace DsfApiTemplate.Models;

// ---------------------------------------------------------------------------
// Entities (internal: never returned directly to consumers)
// ---------------------------------------------------------------------------

public class TodoItem
{
    /// <summary>External identifier (UUID), never a sequential database ID (Standard §8).</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Pseudonymised owner reference; used to make sure users only see their own items.</summary>
    public string OwnerRef { get; set; } = "";

    public string Name { get; set; } = "";
    public bool IsComplete { get; set; }

    /// <summary>Incremented on every change; exposed as the ETag for optimistic concurrency (Standard §14).</summary>
    public int Version { get; set; } = 1;
}

public class ContactInfo
{
    /// <summary>Pseudonymised owner reference (the Civil ID / CY Login identifier is NOT used as a key).</summary>
    [Key]
    public string OwnerRef { get; set; } = "";

    public string? Email { get; set; }
    public string? MobileTelephone { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// ---------------------------------------------------------------------------
// Request / response models (what consumers see)
// ---------------------------------------------------------------------------

public sealed record TodoItemResponse(Guid Id, string Name, bool IsComplete)
{
    public static TodoItemResponse From(TodoItem i) => new(i.Id, i.Name, i.IsComplete);
}

public sealed class TodoItemRequest
{
    [Required, StringLength(200, MinimumLength = 1)]
    public string Name { get; set; } = "";

    public bool IsComplete { get; set; }
}

public sealed record ContactInfoResponse(string? Email, string? MobileTelephone, DateTimeOffset UpdatedAt);

public sealed class ContactInfoRequest
{
    [EmailAddress, StringLength(254)]
    public string? Email { get; set; }

    /// <summary>Cyprus mobile number, 8 digits starting with 9 (e.g. 99123456).</summary>
    [RegularExpression("^9[0-9]{7}$", ErrorMessage = "Must be a Cyprus mobile number, e.g. 99123456.")]
    public string? MobileTelephone { get; set; }
}

/// <summary>Collection response with paging information (Standard BP 4).</summary>
public sealed record PagedResponse<T>(IReadOnlyList<T> Items, int Offset, int Limit, int Total, string? Next);

public sealed class PagingQuery
{
    public const int MaxLimit = 100;

    /// <summary>Zero-based offset of the first item to return.</summary>
    [Range(0, int.MaxValue)]
    public int Offset { get; set; }

    /// <summary>Maximum number of items to return (1-100, default 20).</summary>
    [Range(1, MaxLimit)]
    public int Limit { get; set; } = 20;
}

/// <summary>Value to validate. Sent in the body, never in the URL, because it is personal data.</summary>
public sealed class ValidationRequest
{
    [Required, StringLength(254)]
    public string Value { get; set; } = "";
}

public sealed record ValidationResponse(bool Valid, string Value);

public sealed record ClaimResponse(string Type, string Value);

public sealed record IdentityEchoResponse(IReadOnlyList<ClaimResponse> Claims);

public sealed class UserFeedbackRequest
{
    [StringLength(500)]
    public string? PageSource { get; set; }

    [StringLength(100)]
    public string? SessionId { get; set; }

    [Range(1, 5)]
    public int Rating { get; set; }

    [StringLength(2000)]
    public string? Description { get; set; }
}

public sealed record UserFeedbackAccepted(Guid FeedbackId);
