using System.Diagnostics;
using LanguageExt;

using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Test.Observability;

public class RepositoryOperationTests
{
    [Fact]
    public void RecordsStableTagsAndSuccess()
    {
        using var capture = new ActivityCapture();

        using (var operation = RepositoryOperation.Start("repo.test.operation", "select"))
        {
            operation.SetResult(Either<Failure, int>.Right(1));
        }

        var activity = Assert.Single(capture.Activities,
            activity => activity.DisplayName == "repo.test.operation");
        Assert.Equal("repo.test.operation", activity.DisplayName);
        Assert.Equal("postgresql", activity.GetTagItem("db.system.name"));
        Assert.Equal("select", activity.GetTagItem("db.operation.name"));
        Assert.Equal("repo.test.operation", activity.GetTagItem("csssg.repository.operation"));
        Assert.Equal("success", activity.GetTagItem("csssg.result"));
        Assert.DoesNotContain(activity.TagObjects,
            tag => tag.Key.Contains("statement", StringComparison.Ordinal));
        Assert.DoesNotContain(activity.TagObjects,
            tag => tag.Key.Contains("parameter", StringComparison.Ordinal));
    }

    [Fact]
    public void MapsFailureResults()
    {
        using var capture = new ActivityCapture();

        using (var operation = RepositoryOperation.Start("repo.test.failure", "update"))
        {
            operation.SetResult(Option<Failure>.Some(Failure.Conflict));
        }

        var activity = Assert.Single(capture.Activities,
            activity => activity.DisplayName == "repo.test.failure");
        Assert.Equal("conflict", activity.GetTagItem("csssg.result"));
        Assert.Equal("update", activity.GetTagItem("db.operation.name"));
    }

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
