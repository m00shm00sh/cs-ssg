using System.Diagnostics;
using System.Net;

namespace CsSsg.Test.JsonApi.Post;

public partial class ApiTests
{
    [Fact]
    public async Task ContentListEmitsSpanAndMetrics()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CsSsg",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                    activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);

        var response = await _client.GetAsync(
            "/api/v1/blog", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await _client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);
        Assert.Contains("csssg_content_operations_total", body);
        Assert.Contains("content_type=\"post\"", body);
        Assert.Contains("operation=\"list\"", body);
        Assert.Contains("result=\"success\"", body);
        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = activities.ToArray();
        Assert.Contains(activitySnapshot, activity => activity.DisplayName == "content.post.list");
    }
}
