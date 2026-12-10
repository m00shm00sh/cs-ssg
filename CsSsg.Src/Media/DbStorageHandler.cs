using System.Runtime.CompilerServices;
using E = LanguageExt;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

/// <summary>
/// Stores blobs in the shared PostgreSQL database.
/// </summary>
[UsesDatabase]
internal sealed class DbStorageHandler : IStorageHandler
{
    internal const string Prefix = "dbmediastorage";

    private static bool TryParseUri(string uri, out Guid id)
    {
        var toks = uri.Split(":");
        if (toks is not [Prefix, _])
        {
            id = Guid.Empty;
            return false;
        }
        return Guid.TryParse(toks[1], out id);
    }

    public string StorageName => "DbMediaStorage";
    string IStorageHandler.Prefix => Prefix;

    public bool CanHandleUri(string uri)
        => TryParseUri(uri, out _);

    public bool CanStore(BlobStoreRequest request) => true;

    public async Task<E.Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri,
        CancellationToken token)
    {
        if (!TryParseUri(uri, out var id))
            throw new ArgumentException("uri has invalid format", nameof(uri));
        var pgConn = await conns.DbContext.GetPostgresConnectionAsync(token);
        return await pgConn.FetchMediaBlobByIdAsync(id, token);
    }

    public async Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Guid saveName,
        Stream data, CancellationToken token)
    {
        var pgConn = await conns.DbContext.GetPostgresConnectionAsync(token);
        var result = await pgConn.InsertMediaBlobAsync(saveName, data, token);
        return result.Map(id => $"{Prefix}:{saveName}");
    }

    public async Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns,
        IEnumerable<string> uris, CancellationToken token)
    {
        var parsedIds = uris.Select(u => (TryParseUri(u, out var id), id)).ToList();
        if (parsedIds.Any(p => !p.Item1))
            throw new ArgumentException("one or more uris have invalid format");
        var ids = parsedIds.Select(p => p.id);
        var pgConn = await conns.DbContext.GetPostgresConnectionAsync(token);
        var matched = await pgConn.DeleteMediaBlobsAsync(ids, token);
        return matched.Select(res =>
        {
            var (id, f) = res;
            return ($"{Prefix}:{id}", f);
        });
    }

    public async IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var id in conns.DbContext.ListAllMediaBlobsAsync(createdBefore, token))
            yield return $"{Prefix}:{id}";
    }
}
