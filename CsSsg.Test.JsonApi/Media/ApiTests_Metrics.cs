using System.Diagnostics;

using CsSsg.Test.JsonApi.Http;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.StreamSupport;

namespace CsSsg.Test.JsonApi.Media;

public partial class ApiTests
{
    [Fact]
    public async Task MediaUploadEmitsSpanAndMetrics()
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

        var (_, token) = await _nextSignedUpUserAsync();
        await using var stream = new RepeatingByteStream(1, 1);
        var file = new TestMedia("a/a", stream);
        var name = $"smiley{_nextFileId}.png";
        var response = await _client.ApiPostFileWithBearerAsync(
            "/media", token, name, file, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        var body = await _client.GetStringAsync("/metrics", TestContext.Current.CancellationToken);
        Assert.Contains("csssg_media_uploads_total", body);
        Assert.Contains("csssg_media_upload_bytes", body);
        Assert.Contains("csssg_content_operations_total", body);
        Assert.Contains("content_type=\"media\"", body);
        Assert.Contains("operation=\"create\"", body);
        Assert.Contains("result=\"success\"", body);
        Activity[] activitySnapshot;
        lock (activities)
            activitySnapshot = activities.ToArray();
        Assert.Contains(activitySnapshot, activity => activity.DisplayName == "content.media.create");
    }
}
