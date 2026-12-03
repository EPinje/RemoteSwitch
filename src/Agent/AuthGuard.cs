using System.Collections.Concurrent;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Agent;

/// <summary>
/// Bearer-token check with a simple per-address lockout:
/// 5 failed attempts within 1 minute locks that address out for 5 minutes.
/// </summary>
public sealed class AuthGuard
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Lockout = TimeSpan.FromMinutes(5);

    private readonly string _token;
    private readonly FileLog _log;
    private readonly ConcurrentDictionary<string, Tracker> _byAddress = new();

    private sealed class Tracker
    {
        public readonly Queue<DateTime> Failures = new();
        public DateTime LockedUntil = DateTime.MinValue;
    }

    public AuthGuard(string token, FileLog log)
    {
        _token = token;
        _log = log;
    }

    public enum Result { Ok, Denied, LockedOut }

    public Result Check(string address, string? authorizationHeader)
    {
        var tracker = _byAddress.GetOrAdd(address, _ => new Tracker());
        var now = DateTime.UtcNow;

        lock (tracker)
        {
            if (tracker.LockedUntil > now) return Result.LockedOut;

            string? presented = null;
            if (authorizationHeader is not null &&
                authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                presented = authorizationHeader["Bearer ".Length..].Trim();
            }

            if (Protocol.TokensEqual(presented, _token))
            {
                tracker.Failures.Clear();
                return Result.Ok;
            }

            // A request without any token is refused but not counted. Guessing needs a token, while requests
            // without one (e.g. a web page poking at this port from the same PC as the tray app) must not be
            // able to lock the real client out.
            if (presented is null) return Result.Denied;

            tracker.Failures.Enqueue(now);
            while (tracker.Failures.Count > 0 && now - tracker.Failures.Peek() > Window)
                tracker.Failures.Dequeue();

            if (tracker.Failures.Count >= MaxFailures)
            {
                tracker.Failures.Clear();
                tracker.LockedUntil = now + Lockout;
                _log.Warn($"Locked out {address} for {Lockout.TotalMinutes:0} min after {MaxFailures} bad tokens");
                return Result.LockedOut;
            }

            _log.Warn($"Bad token from {address}");
            return Result.Denied;
        }
    }
}
