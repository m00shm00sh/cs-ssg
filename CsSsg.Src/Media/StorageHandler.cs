using E = LanguageExt;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

/// <summary>
/// The scoped services a storage handler needs to reach its backend for one request.
/// </summary>
/// <remarks>
/// This remains a per-request dependency-injection parameter instead of being injected into an
/// <see cref="IStorageHandler"/>: handlers are registered as singletons, while <see cref="StorageConnections"/>
/// transitively depends on the request-scoped <see cref="AppDbContext"/> and any other scoped services it may
/// grow to include. Passing the scoped instance into each handler call keeps request state out of the singleton
/// and lets every operation within a request share the same database context.
/// </remarks>
internal record StorageConnections(AppDbContext DbContext);

/// <summary>
/// Describes a blob that a storage handler is being asked to store.
/// </summary>
/// <param name="Size">blob length in bytes</param>
/// <param name="ContentType">MIME type of the blob</param>
internal readonly record struct BlobStoreRequest(long Size, string ContentType);

/// <summary>
/// Marks the storage handler that uses the shared <see cref="StorageConnections"/> database connection.
/// At most one registered handler may have this attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
internal sealed class UsesDatabaseAttribute : Attribute;

/// <summary>
/// Stores and retrieves blobs for one storage backend.
/// </summary>
/// <remarks>
/// Handlers are registered with dependency injection in preferred order; the first handler that accepts an
/// operation services it. See <see cref="Resolver"/> for the fan-out and availability rules.
/// Handlers are singletons, so request-scoped state is supplied per call through the <see cref="StorageConnections"/>
/// parameter rather than by constructor injection.
/// </remarks>
internal interface IStorageHandler
{
    string StorageName { get; }

    /// <summary>
    /// Prefix for this handler's blob locations.
    /// </summary>
    /// <remarks>
    /// Locations are formed as <c>"{Prefix}:{uuid}"</c> and the prefix must be unique across all
    /// registered handlers. The save flow journals this location before writing the blob, so the mapping
    /// from save name to handler is known without a separate lookup table.
    /// </remarks>
    string Prefix { get; }

    bool CanHandleUri(string uri);

    /// <summary>
    /// Whether this handler is willing to store the described blob.
    /// </summary>
    bool CanStore(BlobStoreRequest request);

    Task<E.Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri,
        CancellationToken token);

    /// <summary>
    /// Stores the blob under <paramref name="saveName"/>.
    /// </summary>
    /// <remarks>
    /// The returned location must be <c>"{Prefix}:{saveName}"</c> so the journal record written before
    /// the storage call matches the location committed to the revision.
    /// </remarks>
    /// <returns>
    /// the blob location on success, <see cref="Failure.Conflict"/> when <paramref name="saveName"/> is already
    /// in use, or another <see cref="Failure"/> when the blob could not be stored.
    /// </returns>
    Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Guid saveName, Stream data,
        CancellationToken token);

    Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns, IEnumerable<string> uris,
        CancellationToken token);

    /// <summary>
    /// Lists blob locations for this handler, optionally only those created before
    /// <paramref name="createdBefore"/>.
    /// </summary>
    IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
        CancellationToken token);
}
