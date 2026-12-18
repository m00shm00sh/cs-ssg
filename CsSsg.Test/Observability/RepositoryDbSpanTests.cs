using System.Diagnostics;

using CsSsg.Src.Observability;
using CsSsg.Src.User;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Observability;

public class RepositoryDbSpanTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _dbFixture;

    public RepositoryDbSpanTests(PostgresFixture dbFixture)
    {
        _dbFixture = dbFixture;
    }

    [Fact]
    public async Task FindUserByEmailEmitsLowRiskSpan()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AppTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                    activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = AppTelemetry.ActivitySource.StartActivity("test.repository-db-span");

        await using var db = _dbFixture.CreateContext();
        await db.FindUserByEmailAsync("missing@observability.test", TestContext.Current.CancellationToken);

        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = activities.ToArray();
        var activity = activitySnapshot.Single(a =>
            a.DisplayName == "repo.user.find_by_email" && a.TraceId == parent!.TraceId);
        Assert.Equal("postgresql", activity.GetTagItem("db.system.name"));
        Assert.Equal("select", activity.GetTagItem("db.operation.name"));
        Assert.Equal("repo.user.find_by_email", activity.GetTagItem("csssg.repository.operation"));
        Assert.Equal("not_found", activity.GetTagItem("csssg.result"));
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Key == "db.statement");
        Assert.DoesNotContain(activity.TagObjects, tag => tag.Key == "db.parameters");
    }
}
