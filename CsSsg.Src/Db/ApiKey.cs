namespace CsSsg.Src.Db;

/// <summary>
/// An API key owned by a user. The plaintext token is never stored; only its hash and a non-secret display
/// prefix are persisted.
/// </summary>
public class ApiKey : IIdTable
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public Guid UserId { get; set; }

    public Guid? CreatedById { get; set; }

    public string Name { get; set; } = null!;

    public string KeyPrefix { get; set; } = null!;

    public byte[] KeyHash { get; set; } = null!;

    public DateTime? ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public DateTime? LastUsedAt { get; set; }

    public virtual User User { get; set; } = null!;

    public virtual User? CreatedBy { get; set; }

    public virtual ICollection<ApiKeyPermit> Permits { get; set; } = new List<ApiKeyPermit>();
}
