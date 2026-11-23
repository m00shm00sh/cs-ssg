using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using E = LanguageExt;

using CsSsg.Src.Db;
using CsSsg.Src.Program;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.Media;

internal record StorageConnections(AppDbContext DbContext);

/// <summary>
/// Describes a blob that a storage handler is being asked to store.
/// </summary>
/// <param name="Size">blob length in bytes</param>
/// <param name="ContentType">MIME type of the blob</param>
internal readonly record struct BlobStoreRequest(long Size, string ContentType);

internal class Resolver
{
    private readonly Features _flags;
    private readonly ILogger<Resolver> _logger;
    private readonly ImmutableArray<IStorageHandler> _storageHandlers;
    private readonly FrozenDictionary<string, IStorageHandler> _storageHandlersByName;

    public Resolver(Features flags, ILogger<Resolver> logger)
    {
        _flags = flags;
        _logger = logger;
        _storageHandlers = BuildListOfAvailableStorageHandlers();
        AssertAtMostOneDatabaseHandler();
        _storageHandlersByName = _storageHandlers
            .ToDictionary(h => h.StorageName)
            .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private ImmutableArray<IStorageHandler> BuildListOfAvailableStorageHandlers()
    {
        var builder = ImmutableArray.CreateBuilder<IStorageHandler>();
        // NOTE: order this list by manual preference so that the first available is the best one
        _flags.Gate(Features.DbMediaStorage, () =>
            builder.Add(new DbStorageHandler())
        );
        if (builder.Count == 0)
            ResolverLogging.LogNoHandlersAvailable_AtConstruction(_logger);
        return builder.DrainToImmutable();
    }

    /// <summary>
    /// Asserts that at most one registered handler uses the shared database connection.
    /// </summary>
    /// <remarks>
    /// <see cref="DeleteBlobsAsync"/> fans out to all matching handlers with <see cref="Task.WhenAll(IEnumerable{Task})"/>.
    /// <see cref="StorageConnections"/> exposes a single <see cref="AppDbContext"/> (and therefore a single underlying
    /// Npgsql connection), so two database-backed handlers running concurrently would corrupt each other's
    /// reader/command state. Independent, non-database handlers may still run concurrently.
    /// </remarks>
    /// <exception cref="InvalidOperationException">when more than one handler uses the shared database</exception>
    private void AssertAtMostOneDatabaseHandler()
    {
        var databaseHandlers = _storageHandlers.Count(h => h.UsesDatabase);
        if (databaseHandlers > 1)
        {
            throw LogMessageAndReturnException(
                () => ResolverLogging.LogMultipleDatabaseHandlers_AtConstruction(_logger, databaseHandlers),
                () => new InvalidOperationException(
                    $"at most one storage handler may use the shared database connection, but {databaseHandlers} were registered"));
        }
    }

    /// <summary>
    /// Checks that every URI has a handler that can service it.
    /// </summary>
    /// <param name="uris">blob locations to check</param>
    /// <returns><c>None</c> when all URIs are handled, otherwise a <see cref="Failure.NoHandler"/></returns>
    public E.Option<Failure> CheckHandlersAvailable(IEnumerable<string> uris)
    {
        if (_storageHandlers.Length == 0)
        {
            ResolverLogging.LogNoHandlersAvailable_AtFind(_logger);
            return Failure.NoHandler;
        }

        foreach (var uri in uris)
        {
            if (_storageHandlers.Any(h => h.CanHandleUri(uri)))
                continue;
            ResolverLogging.LogCouldNotFindHandler_ForUri(_logger, uri);
            return Failure.NoHandler;
        }

        return E.Option<Failure>.None;
    }

    public Task<E.Either<Failure, Stream>> FetchBlobAsync(StorageConnections conns, string uri, CancellationToken token)
    {
        var handler = _storageHandlers.FirstOrDefault(h => h.CanHandleUri(uri));
        return handler is null
            ? Task.FromResult<E.Either<Failure, Stream>>(Failure.NoHandler)
            : handler.FetchBlobByIdAsync(conns, uri, token);
    }

    public Task<E.Either<Failure, string>> SaveBlobAsync(StorageConnections conns, BlobStoreRequest request,
        Stream data, CancellationToken token)
    {
        if (!data.CanSeek || data.Position != 0)
            throw LogMessageAndReturnException(
                () => ResolverLogging.LogInvalidStreamState(_logger, data.CanSeek, data.CanSeek ? data.Position : -1L),
                () => new ArgumentException("stream must be seekable and rewound", nameof(data)));

        var handler = _storageHandlers.FirstOrDefault(h => h.CanStore(request));
        return handler is null
            ? Task.FromResult<E.Either<Failure, string>>(Failure.NoHandler)
            : handler.InsertBlobAsync(conns, data, token);
    }

    // NOTE: uris is IEnumerable not IAsyncEnumerable to force a prior command (like a DELETE RETURNING) to finish
    public async Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns, IEnumerable<string> uris,
        CancellationToken token)
    {
        if (_storageHandlers.Length == 0)
            return uris.Select(u => (u, Failure.NoHandler)).ToList();

        Dictionary<IStorageHandler, ISet<string>> handlers = new();
        foreach (var uri in uris)
        {
            var handler = _storageHandlers.FirstOrDefault(h => h.CanHandleUri(uri))
                ?? MissingHandler;
            if (!handlers.TryGetValue(handler, out var set))
            {
                set = new HashSet<string>();
                handlers[handler] = set;
            }
            set.Add(uri);
        }

        // Safe to fan out: AssertAtMostOneDatabaseHandler guarantees at most one handler touches the shared
        // database connection, so independent handlers can run concurrently.
        var results = (await Task.WhenAll(
                handlers.Select(h =>
                    h.Key.DeleteBlobsAsync(conns, h.Value, token))))
            .SelectMany(kvp => kvp);
        return results;
    }

    public IAsyncEnumerable<string> ListBlobsForResolverAsync(StorageConnections conns, string resolver,
        CancellationToken token)
        => _storageHandlersByName.TryGetValue(resolver, out var handler)
            ? handler.ListBlobsAsync(conns, token)
            : throw LogMessageAndReturnException(
                () => ResolverLogging.LogCouldNotFindHandler_ForResolver(_logger, resolver),
                () => new InvalidOperationException("couldn't find supported storage handler"));

    internal interface IStorageHandler
    {
        string StorageName { get; }

        /// <summary>
        /// Whether this handler uses the shared <see cref="StorageConnections"/> database connection.
        /// At most one registered handler may set this to <c>true</c>; see <see cref="AssertAtMostOneDatabaseHandler"/>.
        /// </summary>
        bool UsesDatabase { get; }

        bool CanHandleUri(string uri);

        /// <summary>
        /// Whether this handler is willing to store the described blob.
        /// </summary>
        bool CanStore(BlobStoreRequest request);
        public Task<E.Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri,
            CancellationToken token);
        public Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Stream data,
            CancellationToken token);
        public Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns, IEnumerable<string> uris,
            CancellationToken token);
        public IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, CancellationToken token);
    }

    // fallback handler that should never match nor ever be invoked
    private class MissingStorageHandler : IStorageHandler
    {
        public string StorageName => "MissingStorageHandler";
        public bool UsesDatabase => false;
        public bool CanHandleUri(string uri) => false;
        public bool CanStore(BlobStoreRequest request) => false;

        public Task<E.Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri, CancellationToken token)
            => Task.FromResult<E.Either<Failure, Stream>>(Failure.NoHandler);

        public Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Stream data, CancellationToken token)
            => Task.FromResult<E.Either<Failure, string>>(Failure.NoHandler);

        public Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns, IEnumerable<string> uris,
            CancellationToken token)
            => Task.FromResult(uris.Select(u => (u, Failure.NoHandler)));

        public IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, CancellationToken token)
            => AsyncEnumerable.Empty<string>();
    }
    private static readonly MissingStorageHandler MissingHandler = new MissingStorageHandler();

    internal class DbStorageHandler : IStorageHandler
    {
        internal const string Prefix = "dbmediatorage";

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
        public bool UsesDatabase => true;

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

        public async Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Stream data, CancellationToken token)
        {
            var pgConn = await conns.DbContext.GetPostgresConnectionAsync(token);
            var result = await pgConn.InsertMediaBlobAsync(data, token);
            return result.Map(id => $"{Prefix}:{id}");
        }

        public async Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns,
            IEnumerable<string> uris,
            CancellationToken token)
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

        public async IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns,
            [EnumeratorCancellation] CancellationToken token)
        {
            var pgConn = await conns.DbContext.GetPostgresConnectionAsync(token);
            // we need to iterate over the enumerable manually instead of passing it through
            // because the connection getter is async and thus the value is not available at the first await point
            await foreach (var id in pgConn.ListAllMediaBlobsAsync(token))
                yield return $"{Prefix}:{id}";
        }
    }

    private TR LogMessageAndReturnException<TR>(Action log, Func<TR> makeException)
        where TR : Exception
    {
        log();
        return makeException();
    }
}

internal static partial class ResolverLogging
{
    [LoggerMessage(LogLevel.Warning, "no media storage handlers available")]
    internal static partial void LogNoHandlersAvailable_AtConstruction(ILogger<Resolver> logger);

    [LoggerMessage(LogLevel.Error,
        "{count} media storage handlers use the shared database connection; at most one is supported")]
    internal static partial void LogMultipleDatabaseHandlers_AtConstruction(ILogger<Resolver> logger, int count);

    [LoggerMessage(LogLevel.Error, "no media storage handlers available")]
    internal static partial void LogNoHandlersAvailable_AtFind(ILogger<Resolver> logger);

    [LoggerMessage(LogLevel.Error, "no media storage handler found for uri {uri}")]
    internal static partial void LogCouldNotFindHandler_ForUri(ILogger<Resolver> logger, string uri);

    [LoggerMessage(LogLevel.Error, "no media storage handler found for resolver {resolver}")]
    internal static partial void LogCouldNotFindHandler_ForResolver(ILogger<Resolver> logger, string resolver);

    [LoggerMessage(LogLevel.Error, "invalid stream state: seekable={canSeek} pos={pos}")]
    internal static partial void LogInvalidStreamState(ILogger<Resolver> logger, bool canSeek, long pos);
}
