using System.Collections.Concurrent;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// Process-local throttle for the <c>last_used_at</c> update. Authentication can be a hot path, so the database
/// is updated at most once per key per interval per instance.
/// </summary>
internal sealed class ApiKeyLastUsedTracker
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, DateTime> _nextAttempts = new();

    internal bool TryBeginAttempt(Guid keyId, DateTime now)
    {
        var next = now.Add(Interval);
        if (_nextAttempts.TryGetValue(keyId, out var existing))
        {
            if (existing > now)
                return false;
            return _nextAttempts.TryUpdate(keyId, next, existing);
        }

        return _nextAttempts.TryAdd(keyId, next);
    }
}
