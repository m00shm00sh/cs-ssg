using System.Diagnostics;

namespace CsSsg.Test.JsonApi.User;

public partial class ApiTests
{
    [Fact]
    public async Task AuthEmitsSpansAndMetrics()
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

        var user = _nextDetails();
        await _signupAsync(user);
        await _loginAsync(user);

        var body = await _client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);
        Assert.Contains("csssg_auth_attempts_total", body);
        Assert.Contains("auth_action=\"signup\"", body);
        Assert.Contains("auth_action=\"login\"", body);
        Assert.Contains("result=\"success\"", body);
        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = activities.ToArray();
        Assert.Contains(activitySnapshot, activity => activity.DisplayName == "auth.signup");
        Assert.Contains(activitySnapshot, activity => activity.DisplayName == "auth.login");
    }
}
