using LanguageExt;

namespace CsSsg.ConsoleLoader.Worker;

internal readonly record struct EntryOpResult(bool Success, string? Slug, string? Error)
{
    public static EntryOpResult Ok(string slug) => new(true, slug, null);

    public static EntryOpResult Fail(string error) => new(false, null, error);
}

internal interface IEntryWorker
{
    Task<Either<FileWorker.ErrorResult, IAsyncDisposable>> PrepareEntryFromFileAsync(string file,
        CancellationToken token);

    Task<IReadOnlyList<EntryOpResult>> BulkUpsertAsync(IReadOnlyList<IAsyncDisposable> entries, Client client,
        CancellationToken token);

    Task<IReadOnlyList<string?>> BulkSetTagsAsync(IReadOnlyList<string> slugs, Client client,
        CancellationToken token);
}
