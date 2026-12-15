namespace CsSsg.Src.Db;

/// <summary>
/// An opt-in grant for one API key and one permit name. A missing row means the key is forbidden from using
/// that permit.
/// </summary>
public class ApiKeyPermit
{
    public Guid ApiKeyId { get; set; }

    public string Permit { get; set; } = null!;

    public ApiKeyPermitMode PermitMode { get; set; }

    public int? PermitLimit { get; set; }

    public int? WindowSeconds { get; set; }

    public int? MaxBatchSize { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public virtual ApiKey ApiKey { get; set; } = null!;
}
