using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Factos.Data.Entities;

/// Factos-only (no upstream table): an /api/v2 client, OAuth 2 `client_credentials`.
/// Bound to one company and acting as the user who created it, never beyond the
/// `view-*` abilities in Scopes. Only the SHA-256 of the secret is stored.
[Table("factos_api_clients")]
[Index(nameof(ClientId), IsUnique = true)]
public class ApiClient
{
    public int Id { get; set; }

    public int CompanyId { get; set; }

    public int UserId { get; set; }

    [MaxLength(255)]
    public string Name { get; set; } = "";

    [MaxLength(64)]
    public string ClientId { get; set; } = "";

    [MaxLength(64)]
    public string SecretHash { get; set; } = "";

    /// Granted abilities, space-separated (OAuth `scope` syntax).
    [MaxLength(1000)]
    public string Scopes { get; set; } = "";

    public DateTime? ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public DateTime? LastUsedAt { get; set; }

    public DateTime? CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
