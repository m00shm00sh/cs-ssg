using System.Diagnostics;

namespace CsSsg.Src.Observability;

/// <summary>
/// Records authentication attempts. Only the action and result classification are recorded; emails, user IDs,
/// IP addresses, and role values must never be attached.
/// </summary>
internal sealed class AuthOperation : IDisposable
{
    private readonly AppMetrics _metrics;
    private readonly string _action;
    private readonly Activity? _activity;
    private string? _result;
    private bool _disposed;

    private AuthOperation(AppMetrics metrics, string action, Activity? activity)
    {
        _metrics = metrics;
        _action = action;
        _activity = activity;
    }

    internal static AuthOperation Start(AppMetrics metrics, string action)
    {
        var activity = AppTelemetry.ActivitySource.HasListeners()
            ? AppTelemetry.ActivitySource.StartActivity($"auth.{action}", ActivityKind.Internal)
            : null;
        activity?.SetTag("csssg.auth.action", action);
        return new AuthOperation(metrics, action, activity);
    }

    internal void SetResult(string result) => _result = result;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var result = _result ?? "error";
        _activity?.SetTag("csssg.result", result);
        if (result == "error")
            _activity?.SetStatus(ActivityStatusCode.Error);

        _metrics.AuthAttempts.Add(1, new TagList
        {
            { "auth.action", _action },
            { "result", result }
        });
        _activity?.Dispose();
    }
}
