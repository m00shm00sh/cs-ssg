using System.Diagnostics;

using Microsoft.EntityFrameworkCore.Diagnostics;

using CsSsg.Src.Observability;

namespace CsSsg.Test.Observability;

public class EfQueryTimingTests
{
    private const string QueryCompilationStarting =
        "Microsoft.EntityFrameworkCore.Query.QueryCompilationStarting";
    private const string CommandExecuting =
        "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";
    private const string CommandExecutedEvent =
        "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";

    [Fact]
    public void CapturesCompileAndExecutionOnCacheMiss()
    {
        using var capture = new ActivityCapture();
        using var observer = new EfDiagnosticObserver();

        using (var operation = RepositoryOperation.Start("repo.test.diag.compile", "select"))
        {
            observer.OnNext(Event(QueryCompilationStarting, new object()));
            observer.OnNext(Event(CommandExecuting, new object()));
            observer.OnNext(Event(CommandExecutedEvent, CommandExecuted(TimeSpan.FromMilliseconds(12))));
            operation.SetResult("success");
        }

        var activity = Assert.Single(capture.Activities,
            a => a.DisplayName == "repo.test.diag.compile");
        Assert.NotNull(activity.GetTagItem("ef.compile.duration_ms"));
        Assert.Equal(12d, activity.GetTagItem("ef.exec.duration_ms"));
        Assert.Equal(1, activity.GetTagItem("ef.command.count"));
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Key == "db.statement");
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Key == "db.parameters");
    }

    [Fact]
    public void OmitsCompileOnCacheHitAndAggregatesCommands()
    {
        using var capture = new ActivityCapture();
        using var observer = new EfDiagnosticObserver();

        using (var operation = RepositoryOperation.Start("repo.test.diag.cache_hit", "update"))
        {
            observer.OnNext(Event(CommandExecuting, new object()));
            observer.OnNext(Event(CommandExecutedEvent, CommandExecuted(TimeSpan.FromMilliseconds(4))));
            observer.OnNext(Event(CommandExecuting, new object()));
            observer.OnNext(Event(CommandExecutedEvent, CommandExecuted(TimeSpan.FromMilliseconds(6))));
            operation.SetResult("success");
        }

        var activity = Assert.Single(capture.Activities,
            a => a.DisplayName == "repo.test.diag.cache_hit");
        Assert.Null(activity.GetTagItem("ef.compile.duration_ms"));
        Assert.Equal(10d, activity.GetTagItem("ef.exec.duration_ms"));
        Assert.Equal(2, activity.GetTagItem("ef.command.count"));
    }

    private static KeyValuePair<string, object?> Event(string name, object payload)
        => new(name, payload);

    private static CommandExecutedEventData CommandExecuted(TimeSpan duration)
        => new(
            eventDefinition: null!,
            messageGenerator: null!,
            connection: null!,
            command: null!,
            logCommandText: string.Empty,
            context: null,
            executeMethod: DbCommandMethod.ExecuteReader,
            commandId: Guid.NewGuid(),
            connectionId: Guid.NewGuid(),
            result: null,
            async: true,
            logParameterValues: false,
            startTime: DateTimeOffset.UtcNow,
            duration: duration,
            commandSource: CommandSource.LinqQuery);

    private sealed class ActivityCapture : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _activities = [];

        internal ActivityCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == AppTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (_activities)
                        _activities.Add(activity);
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        internal Activity[] Activities
        {
            get
            {
                lock (_activities)
                    return _activities.ToArray();
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
