namespace CsSsg.Src.Db;

/// <summary>
/// Permanent tombstone for a revoked API-key permit bucket name. Inserting a tombstone deletes existing
/// grants for the permit; revoked permits can never be issued again and tombstones cannot be edited/deleted.
/// </summary>
public class ApiKeyPermitRevocation
{
    public string Permit { get; set; } = null!;

    public DateTime RevokedAt { get; set; }
}
