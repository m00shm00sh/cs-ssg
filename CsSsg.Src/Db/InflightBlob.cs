namespace CsSsg.Src.Db;

/// <summary>
/// A pending blob operation recorded in the transient in-flight journal.
/// </summary>
/// <remarks>
/// Rows are short-lived: they are removed once the operation they describe is confirmed. The journal is written
/// and cleared with raw commands (see <c>Media.RepositoryExtensions</c>) because those paths rely on
/// <c>ON CONFLICT DO NOTHING</c> and bulk inserts; this entity exists so reads can use EF.
/// </remarks>
public class InflightBlob
{
    public string Location { get; set; } = null!;

    public InflightBlobState State { get; set; }

    public DateTime StartedAt { get; set; }
}
