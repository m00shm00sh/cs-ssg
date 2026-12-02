using LanguageExt;

namespace CsSsg.ConsoleLoader.Worker;

internal interface IEntryWorker
{
    Task<Either<FileWorker.ErrorResult, IAsyncDisposable>> PrepareEntryFromFileAsync(string file,
        CancellationToken token);
    Task<FileWorker.FileResult> TryUpdateAsync(IAsyncDisposable entry, Client client, CancellationToken token);
    Task<FileWorker.FileResult> TryCreateAsync(IAsyncDisposable entry, Client client, CancellationToken token);
    string TagsLink(string slug);
}
