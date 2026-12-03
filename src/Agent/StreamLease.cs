using RemoteSwitch.Shared;

namespace RemoteSwitch.Agent;

/// <summary>
/// The host's own safety net for the automatic lock. While a Moonlight stream runs, the tray app sends
/// "still streaming" every few seconds. If that stops without a proper end (the other PC went to sleep,
/// lost its network, or the tray app was closed), the agent locks the host PC by itself.
/// </summary>
public sealed class StreamLease
{
    private readonly FileLog _log;
    private readonly object _gate = new();
    private DateTime? _expiresUtc;

    public StreamLease(FileLog log) => _log = log;

    public bool Active
    {
        get { lock (_gate) return _expiresUtc is not null; }
    }

    /// <summary>The tray app says a stream is running.</summary>
    public void Touch()
    {
        lock (_gate)
        {
            if (_expiresUtc is null) _log.Info("Stream lease started");
            _expiresUtc = DateTime.UtcNow.AddSeconds(Protocol.LeaseSeconds);
        }
    }

    /// <summary>The stream ended in a known way (switched to Remote Desktop, or the host was locked).</summary>
    public void End(string why)
    {
        lock (_gate)
        {
            if (_expiresUtc is null) return;
            _expiresUtc = null;
            _log.Info($"Stream lease ended ({why})");
        }
    }

    /// <summary>Runs for the agent's lifetime; calls <paramref name="lockHost"/> when the lease runs out.</summary>
    public async Task RunAsync(Func<CancellationToken, Task<LockResultDto>> lockHost, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);

                bool expired;
                lock (_gate)
                {
                    expired = _expiresUtc is { } t && DateTime.UtcNow > t;
                    if (expired) _expiresUtc = null;
                }
                if (!expired) continue;

                _log.Warn($"No stream keepalive for {Protocol.LeaseSeconds} s: locking the host PC");
                var r = await lockHost(ct);
                _log.Info($"Lease lock: locked={r.Locked} ({r.Reason})");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error($"Lease lock failed: {ex.Message}");
            }
        }
    }
}
