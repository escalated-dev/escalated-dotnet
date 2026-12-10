using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Escalated.Models;

/// <summary>
/// An AI provider an admin connected for AI assist (docs/ai-assist.md). The API
/// key is sealed with ASP.NET Data Protection and never leaves the server: pages
/// only learn whether one is set.
/// </summary>
public class AiConnection
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary><c>openai_compatible</c> or <c>anthropic</c>.</summary>
    [Required]
    [MaxLength(32)]
    public string Driver { get; set; } = string.Empty;

    [Required]
    [MaxLength(500)]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>The sealed API key; null for a server that needs none.</summary>
    [JsonIgnore]
    public string? ApiKey { get; set; }

    [Required]
    [MaxLength(200)]
    public string Model { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
