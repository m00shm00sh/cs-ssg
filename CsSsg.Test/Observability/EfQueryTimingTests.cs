using System.Diagnostics;

using Microsoft.EntityFrameworkCore.Diagnostics;

using CsSsg.Src.Observability;

namespace CsSsg.Test.Observability;

public class EfQueryTimingTests
{
    [Fact]
    public void CapturesCompileAndExecutionOnCacheMiss()
    {
        using var capture = new ActivityCapture();
        using var efListener = new DiagnosticListener("Microsoft.EntityFrameworkCore");
        using var observer = new EfDiagnosticObserver();

        using (var operation = RepositoryOperation.Start("repo.test.diag.compile", "select"))
        {
            efListener.Write("Microsoft.EntityFrameworkCore.Query.QueryCompilationStarting", new object());
            efListener.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting", new object());
            efListener.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted",
                CommandExecuted(TimeSpan.FromMilliseconds(12)));
            operation.SetResult("success");
        }

        var activity = Assert.Single(capture.Activities);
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
        using var efListener = new DiagnosticListener("Microsoft.EntityFrameworkCore");
        using var observer = new EfDiagnosticObserver();

        using (var operation = RepositoryOperation.Start("repo.test.diag.cache_hit", "update"))
        {
            efListener.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting", new object());
            efListener.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted",
                CommandExecuted(TimeSpan.FromMilliseconds(4)));
            efListener.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting", new object());
            efListener.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted",
                CommandExecuted(TimeSpan.FromMilliseconds(6)));
            operation.SetResult("success");
        }

        var activity = Assert.Single(capture.Activities);
        Assert.Null(activity.GetTagItem("ef.compile.duration_ms"));
        Assert.Equal(10d, activity.GetTagItem("ef.exec.duration_ms"));
        Assert.Equal(2, activity.GetTagItem("ef.command.count"));
    }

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

        internal ActivityCapture()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == AppTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (Activities)
                        Activities.Add(activity);
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        internal List<Activity> Activities { get; } = [];

        public void Dispose() => _listener.Dispose();
    }
}
