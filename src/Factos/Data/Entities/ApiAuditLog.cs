using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Factos.Data.Entities;

/// Factos-only: one row per /api/v2 write attempt that got past authentication, refused
/// or not. A successful request sent with an `Idempotency-Key` keeps its key, the hash of
/// the request and the response, so a retry is answered from here instead of run twice.
[Table("factos_api_audit_logs")]
[Index(nameof(ApiClientId), nameof(IdempotencyKey), IsUnique = true)]
public class ApiAuditLog
{
    public long Id { get; set; }

    public int ApiClientId { get; set; }

    public int CompanyId { get; set; }

    [MaxLength(10)]
    public string Method { get; set; } = "";

    [MaxLength(255)]
    public string Path { get; set; } = "";

    public int Status { get; set; }

    public long? ResourceId { get; set; }

    [MaxLength(255)]
    public string? IdempotencyKey { get; set; }

    [MaxLength(64)]
    public string? RequestHash { get; set; }

    public string? Response { get; set; }

    public DateTime? CreatedAt { get; set; }
}
