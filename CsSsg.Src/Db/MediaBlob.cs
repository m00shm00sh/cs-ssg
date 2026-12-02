namespace CsSsg.Src.Db;

/// <summary>
/// A media blob.
/// </summary>
public class MediaBlob : IIdTable
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    /* SKIP: this column is not used by EF
     * public byte[] Contents { get; set; }
     */
}
