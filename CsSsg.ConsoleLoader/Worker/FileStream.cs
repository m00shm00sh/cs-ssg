using MObject = CsSsg.Src.Media.Object;

namespace CsSsg.ConsoleLoader.Worker;

/// <summary>
/// Pairs media metadata with the stream that holds its contents.
/// </summary>
/// <remarks>
/// This type is internal rather than private because both <see cref="MediaWorker"/> and
/// <see cref="Client"/> need to pass the pair around while keeping the file request methods'
/// argument counts unchanged.
/// </remarks>
internal sealed record FileStream(MObject File, Stream Data) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Data.DisposeAsync();
}
