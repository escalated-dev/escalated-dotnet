using System.ComponentModel.DataAnnotations;

namespace Escalated.Models;

public sealed class ExtensionCode
{
    [Key, MaxLength(64)] public required string Digest { get; set; }
    [MaxLength(43)] public required string Challenge { get; set; }
    [MaxLength(128)] public required string RedirectUri { get; set; }
    [MaxLength(32)] public required string ExtensionId { get; set; }
    [MaxLength(128)] public required string ClientName { get; set; }
    public int UserId { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool Used { get; set; }
    public int? IssuedTokenId { get; set; }
}
