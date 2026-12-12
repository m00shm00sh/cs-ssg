using System.Diagnostics;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CsSsg.Src.Observability;

/// <summary>
/// Enriches the current repository span with EF Core query compile/execution timings. Only durations and command
/// counts are read; command text, parameters, and exception payloads are never captured.
/// </summary>
internal sealed class EfDiagnosticObserver : IObserver<DiagnosticListener>,
    IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string ListenerName = "Microsoft.EntityFrameworkCore";
    private const string QueryCompilationStarting =
        "Microsoft.EntityFrameworkCore.Query.QueryCompilationStarting";
    private const string CommandExecuting =
        "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";
    private const string CommandExecuted =
        "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";

    private readonly IDisposable _allListenersSubscription;
    private readonly object _subscriptionsGate = new();
    private readonly Dictionary<DiagnosticListener, IDisposable> _subscriptions = [];

    public EfDiagnosticObserver()
    {
        _allListenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name != ListenerName)
            return;

        // EF can create more than one listener (for example, one per service provider). Keep them all so a
        // later listener cannot silently replace an earlier subscription.
        lock (_subscriptionsGate)
        {
            if (_subscriptions.ContainsKey(value))
                return;

            _subscriptions[value] = value.Subscribe(this);
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        var state = RepositoryOperationState.Current.Value;
        if (state is null)
            return;

        switch (value.Key)
        {
            case QueryCompilationStarting:
                state.CompileStartedTimestamp ??= Stopwatch.GetTimestamp();
                break;
            case CommandExecuting:
                if (state.CompileStartedTimestamp is { } started && state.CompileDurationMs is null)
                {
                    state.CompileDurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    state.CompileStartedTimestamp = null;
                }
                break;
            case CommandExecuted when value.Value is CommandEndEventData command:
                state.CommandCount++;
                state.ExecDurationMs += command.Duration.TotalMilliseconds;
                break;
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        lock (_subscriptionsGate)
        {
            foreach (var subscription in _subscriptions.Values)
                subscription.Dispose();
            _subscriptions.Clear();
        }

        _allListenersSubscription.Dispose();
    }
}
