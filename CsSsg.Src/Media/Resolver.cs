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

    /// <summary>
    /// Whether at least one storage handler is registered.
    /// </summary>
    public bool HasHandlers => _storageHandlers.Length != 0;

    public Resolver(Features flags, ILogger<Resolver> logger)
    {
        _flags = flags;
        _logger = logger;
        _storageHandlers = BuildListOfAvailableStorageHandlers();
        AssertAtMostOneDatabaseHandler();
        AssertUniquePrefixes();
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
    /// Asserts that every handler has a distinct location prefix.
    /// </summary>
    /// <remarks>
    /// Locations are formed as <c>prefix:uuid</c>, so a shared prefix would make a journal location ambiguous
    /// across handlers.
    /// </remarks>
    /// <exception cref="InvalidOperationException">when two handlers share a prefix</exception>
    private void AssertUniquePrefixes()
    {
        var duplicate = _storageHandlers
            .GroupBy(h => h.Prefix, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is null)
            return;

        throw LogMessageAndReturnException(
            () => ResolverLogging.LogDuplicatePrefix_AtConstruction(_logger, duplicate.Key),
            () => new InvalidOperationException(
                $"storage handler prefix '{duplicate.Key}' is used by multiple handlers"));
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

    public async Task<E.Either<Failure, string>> SaveBlobAsync(StorageConnections conns, BlobStoreRequest request,
        Stream data, CancellationToken token)
    {
        if (!data.CanSeek || data.Position != 0)
            throw LogMessageAndReturnException(
                () => ResolverLogging.LogInvalidStreamState(_logger, data.CanSeek, data.CanSeek ? data.Position : -1L),
                () => new ArgumentException("stream must be seekable and rewound", nameof(data)));

        // the save name is generated here, before dispatch, so every handler receives the same known name and can
        // detect an overwrite as a conflict instead of silently replacing an existing blob
        var saveName = Guid.CreateVersion7();
        ResolverLogging.LogSaveToKnownName_Start(_logger, saveName);
        try
        {
            var handler = _storageHandlers.FirstOrDefault(h => h.CanStore(request));
            if (handler is null)
                return Failure.NoHandler;

            var location = $"{handler.Prefix}:{saveName}";
            // journal the write before touching storage: if the process dies after the write but before the
            // metadata commit, the collector still knows which blob to reap
            if (await conns.DbContext.TryRegisterInflightWriteAsync(location, token) is { } journalFailure)
                return journalFailure;

            return await handler.InsertBlobAsync(conns, saveName, data, token);
        }
        finally
        {
            ResolverLogging.LogSaveToKnownName_End(_logger, saveName);
        }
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

    /// <summary>
    /// Lists blobs from every registered storage handler, optionally limited to blobs created before
    /// <paramref name="createdBefore"/>.
    /// </summary>
    /// <remarks>
    /// Orphan detection is intentionally left to callers: the preserved creation timestamps let a caller
    /// compare handler listings against referenced locations without issuing a handler-specific anti-join.
    /// </remarks>
    public async IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
        [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var handler in _storageHandlers)
        {
            await foreach (var uri in handler.ListBlobsAsync(conns, createdBefore, token))
                yield return uri;
        }
    }

    public IAsyncEnumerable<string> ListBlobsForResolverAsync(StorageConnections conns, string resolver,
        DateTime? createdBefore, CancellationToken token)
        => _storageHandlersByName.TryGetValue(resolver, out var handler)
            ? handler.ListBlobsAsync(conns, createdBefore, token)
            : throw LogMessageAndReturnException(
                () => ResolverLogging.LogCouldNotFindHandler_ForResolver(_logger, resolver),
                () => new InvalidOperationException("couldn't find supported storage handler"));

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
        public Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Guid saveName, Stream data,
            CancellationToken token);
        public Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns, IEnumerable<string> uris,
            CancellationToken token);

        /// <summary>
        /// Lists blob locations for this handler, optionally only those created before
        /// <paramref name="createdBefore"/>.
        /// </summary>
        public IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
            CancellationToken token);
    }

    // fallback handler that should never match nor ever be invoked
    private class MissingStorageHandler : IStorageHandler
    {
        public string StorageName => "MissingStorageHandler";
        public string Prefix => "missing";
        public bool UsesDatabase => false;
        public bool CanHandleUri(string uri) => false;
        public bool CanStore(BlobStoreRequest request) => false;

        public Task<E.Either<Failure, Stream>> FetchBlobByIdAsync(StorageConnections conns, string uri, CancellationToken token)
            => Task.FromResult<E.Either<Failure, Stream>>(Failure.NoHandler);

        public Task<E.Either<Failure, string>> InsertBlobAsync(StorageConnections conns, Guid saveName, Stream data,
            CancellationToken token)
            => Task.FromResult<E.Either<Failure, string>>(Failure.NoHandler);

        public Task<IEnumerable<(string, Failure)>> DeleteBlobsAsync(StorageConnections conns, IEnumerable<string> uris,
            CancellationToken token)
            => Task.FromResult(uris.Select(u => (u, Failure.NoHandler)));

        public IAsyncEnumerable<string> ListBlobsAsync(StorageConnections conns, DateTime? createdBefore,
            CancellationToken token)
            => AsyncEnumerable.Empty<string>();
    }
    private static readonly MissingStorageHandler MissingHandler = new MissingStorageHandler();

    internal class DbStorageHandler : IStorageHandler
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

    [LoggerMessage(LogLevel.Error,
        "storage handler prefix {prefix} is used by multiple handlers")]
    internal static partial void LogDuplicatePrefix_AtConstruction(ILogger<Resolver> logger, string prefix);

    [LoggerMessage(LogLevel.Error, "no media storage handlers available")]
    internal static partial void LogNoHandlersAvailable_AtFind(ILogger<Resolver> logger);

    [LoggerMessage(LogLevel.Error, "no media storage handler found for uri {uri}")]
    internal static partial void LogCouldNotFindHandler_ForUri(ILogger<Resolver> logger, string uri);

    [LoggerMessage(LogLevel.Error, "no media storage handler found for resolver {resolver}")]
    internal static partial void LogCouldNotFindHandler_ForResolver(ILogger<Resolver> logger, string resolver);

    [LoggerMessage(LogLevel.Error, "invalid stream state: seekable={canSeek} pos={pos}")]
    internal static partial void LogInvalidStreamState(ILogger<Resolver> logger, bool canSeek, long pos);

    [LoggerMessage(LogLevel.Information, "save blob to known name {saveName}: start")]
    internal static partial void LogSaveToKnownName_Start(ILogger<Resolver> logger, Guid saveName);

    [LoggerMessage(LogLevel.Information, "save blob to known name {saveName}: end")]
    internal static partial void LogSaveToKnownName_End(ILogger<Resolver> logger, Guid saveName);
}
