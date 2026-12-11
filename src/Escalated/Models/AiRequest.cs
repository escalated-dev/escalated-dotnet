using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Escalated.Models;

/// <summary>
/// One AI assist request, kept for the usage table on the admin page. The prompt
/// and response are stored, sealed, only while <c>ai_log_content</c> is on.
/// </summary>
public class AiRequest
{
    [Key]
    public int Id { get; set; }

    [MaxLength(255)]
    public string? UserId { get; set; }

    public int? TicketId { get; set; }

    public int? AiConnectionId { get; set; }

    /// <summary><c>suggest_reply</c>, <c>summarize</c> or <c>rewrite</c>.</summary>
    [Required]
    [MaxLength(32)]
    public string Feature { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? Model { get; set; }

    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? DurationMs { get; set; }

    /// <summary><c>success</c> or <c>error</c>.</summary>
    [Required]
    [MaxLength(16)]
    public string Status { get; set; } = "success";

    [MaxLength(500)]
    public string? Error { get; set; }

    [JsonIgnore]
    public string? Prompt { get; set; }

    [JsonIgnore]
    public string? Response { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
