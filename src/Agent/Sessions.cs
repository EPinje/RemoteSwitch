using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Agent;

/// <summary>Reads Windows sessions (WTS API) and moves a user's session back to the physical console.</summary>
public sealed class Sessions
{
    private readonly FileLog _log;
    private readonly bool _dryRun;
    private readonly bool _allowReattach;
    private readonly SemaphoreSlim _moveLock = new(1, 1);

    /// <summary>How long a prepared Remote Desktop session may be reattached after the client closed its window.</summary>
    public static readonly TimeSpan PrepareWindow = TimeSpan.FromSeconds(15);
    private (int Id, string? User, DateTime At)? _prepared;

    private readonly string _allowedUser;

    public Sessions(FileLog log, bool dryRun, bool allowReattachDisconnected, string? allowedUser = null)
    {
        _log = log;
        _dryRun = dryRun;
        _allowReattach = allowReattachDisconnected;
        _allowedUser = (allowedUser ?? "").Trim();
    }

    /// <summary>
    /// True when the agent may act on this user's session. With no allowed user configured, any user passes.
    /// "PCNAME\name" must match fully; a bare "name" matches that user name in any domain.
    /// </summary>
    public bool IsAllowed(string? user)
    {
        if (_allowedUser.Length == 0) return true;
        return UserNames.Matches(_allowedUser, user);
    }

    /// <summary>Null when the user on the host's screen may be served; otherwise the reason why not.</summary>
    public string? ConsoleUserRefusal()
    {
        if (_allowedUser.Length == 0) return null;
        var consoleId = ConsoleSessionId();
        var console = Enumerate().FirstOrDefault(s => s.Id == consoleId);
        if (console is null || string.IsNullOrEmpty(console.User)) return null; // nobody signed in: handled elsewhere
        return IsAllowed(console.User) ? null : "Another user is signed in on the host PC's screen.";
    }

    public StatusDto GetStatus()
    {
        var sessions = Enumerate();
        var consoleId = ConsoleSessionId();
        var console = sessions.FirstOrDefault(s => s.Id == consoleId);
        var rdp = ActiveRdp(sessions);
        var hasUser = console is { State: "Active" } && !string.IsNullOrEmpty(console.User);

        return new StatusDto(
            Machine: Environment.MachineName,
            ConsoleSessionId: consoleId,
            ConsoleUser: console?.User,
            ConsoleHasUser: hasUser,
            RdpActive: rdp is not null,
            RdpSessionId: rdp?.Id,
            RdpUser: rdp?.User,
            StreamHostRunning: StreamHostRunning(),
            Sessions: sessions,
            DryRun: _dryRun,
            ConsoleLocked: hasUser && IsLocked(consoleId) == true,
            AgentVersion: Protocol.Version,
            AllowedUser: _allowedUser.Length == 0 ? null : _allowedUser);
    }

    /// <summary>
    /// True when the session shows the Windows lock screen (normal lock), false when unlocked,
    /// null when Windows doesn't say. Uses WTSSessionInfoEx.
    /// </summary>
    public static bool? IsLocked(int sessionId)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSSessionInfoEx, out var buf, out var bytes))
            return null;
        try
        {
            if (bytes < 20 || Marshal.ReadInt32(buf, 0) != 1) return null; // Level must be 1
            // WTSINFOEX_LEVEL1 starts at offset 8 (the union holds LARGE_INTEGERs, so it is 8-byte aligned):
            // SessionId @8, SessionState @12, SessionFlags @16. Check the id to be sure of the layout.
            if (Marshal.ReadInt32(buf, 8) != sessionId) return null;
            return Marshal.ReadInt32(buf, 16) switch
            {
                WTS_SESSIONSTATE_LOCK => true,
                WTS_SESSIONSTATE_UNLOCK => false,
                _ => null,
            };
        }
        finally
        {
            WTSFreeMemory(buf);
        }
    }

    /// <summary>
    /// Step 1 of a quiet switch to Moonlight: remember the live Remote Desktop session. The client then
    /// closes its Remote Desktop window (which disconnects the session without any notice) and calls
    /// /to-console, which may reattach exactly this session within <see cref="PrepareWindow"/>.
    /// </summary>
    public async Task<PrepareResultDto> PrepareMoveAsync(CancellationToken ct)
    {
        await _moveLock.WaitAsync(ct);
        try
        {
            var rdp = ActiveRdp(Enumerate());
            if (rdp is null)
            {
                _prepared = null;
                return new PrepareResultDto(null, "No live Remote Desktop session.");
            }

            _prepared = (rdp.Id, rdp.User, DateTime.UtcNow);
            _log.Info($"Prepared move of Remote Desktop session {rdp.Id} ({rdp.User})");
            return new PrepareResultDto(rdp.Id, $"Remote Desktop session {rdp.Id} ({rdp.User}) can be moved for {PrepareWindow.TotalSeconds:0} s.");
        }
        finally
        {
            _moveLock.Release();
        }
    }

    public async Task<ToConsoleResultDto> MoveToConsoleAsync(CancellationToken ct)
    {
        await _moveLock.WaitAsync(ct);
        try
        {
            var sessions = Enumerate();
            var consoleId = ConsoleSessionId();
            var console = sessions.FirstOrDefault(s => s.Id == consoleId);
            var consoleHasUser = console is { State: "Active" } && !string.IsNullOrEmpty(console.User);

            // 1) A live Remote Desktop session (you were just using it): move it to the console.
            // 2) A session left disconnected (Remote Desktop closed without signing out) is only reattached
            //    when AllowReattachDisconnected is on. By default it is not: Moonlight then shows the lock screen
            //    and a normal sign-in is needed, so nobody at the host PC gets an unlocked desktop unasked.
            var target = ActiveRdp(sessions);
            var disconnected = consoleHasUser ? null
                : sessions.FirstOrDefault(s => s.State == "Disconnected" && !string.IsNullOrEmpty(s.User) && IsAllowed(s.User));

            // 1b) The Remote Desktop session prepared a moment ago, which the client has just disconnected
            //     by closing its window. Only that session, same user, and only within PrepareWindow.
            var prepared = _prepared;
            _prepared = null;
            if (target is null && !consoleHasUser && prepared is { } prep && DateTime.UtcNow - prep.At < PrepareWindow)
            {
                var same = sessions.FirstOrDefault(s =>
                    s.Id == prep.Id && s.State == "Disconnected" && string.Equals(s.User, prep.User, StringComparison.OrdinalIgnoreCase));
                if (same is not null)
                {
                    _log.Info($"Reattaching prepared session {same.Id} ({same.User}), disconnected by the client just now");
                    target = same;
                    disconnected = null;
                }
            }

            // A live Remote Desktop session of a user the agent does not serve: say so, instead of
            // letting Moonlight open on a lock screen while Remote Desktop stays connected.
            if (target is null)
            {
                var foreign = sessions.FirstOrDefault(s =>
                    s.State == "Active" &&
                    s.Station.StartsWith("RDP-Tcp#", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(s.User) &&
                    !IsAllowed(s.User));
                if (foreign is not null)
                {
                    _log.Info($"Refused: Remote Desktop session {foreign.Id} belongs to {foreign.User}, allowed user is {_allowedUser}");
                    return new ToConsoleResultDto(false, false,
                        $"The Remote Desktop session belongs to {foreign.User}, but the agent only serves \"{_allowedUser}\". " +
                        "On the host PC, rerun install-agent.ps1 with -User and the right name.");
                }
            }

            if (target is null && disconnected is not null)
            {
                if (!_allowReattach)
                {
                    return new ToConsoleResultDto(false, false,
                        "Session is disconnected; sign in on the lock screen in Moonlight.", NeedsSignIn: true);
                }
                target = disconnected;
            }

            if (target is null)
            {
                return consoleHasUser
                    ? new ToConsoleResultDto(false, true, $"Already on console (session {consoleId}, {console!.User}).")
                    : new ToConsoleResultDto(false, false, "Nobody is signed in: sign in on the lock screen in Moonlight.", NeedsSignIn: true);
            }

            if (_dryRun)
            {
                _log.Info($"[dry-run] would run: tscon {target.Id} /dest:console");
                return new ToConsoleResultDto(false, false, $"Dry run: would run 'tscon {target.Id} /dest:console' for {target.User}.");
            }

            var error = await RunTsconAsync(target, ct);
            return error is null
                ? new ToConsoleResultDto(true, false, $"Moved session {target.Id} ({target.User}) to the console.")
                : new ToConsoleResultDto(false, false, error);
        }
        finally
        {
            _moveLock.Release();
        }
    }

    /// <summary>Moves a session to the host's own screen with tscon. Returns null on success, else the error.</summary>
    private async Task<string?> RunTsconAsync(SessionInfo target, CancellationToken ct)
    {
        var args = $"{target.Id} /dest:console";
        var tscon = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tscon.exe");
        var psi = new ProcessStartInfo(tscon, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        _log.Info($"Running: tscon {args} (user {target.User}, station {target.Station})");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start tscon.exe");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        var output = ((await stdout) + " " + (await stderr)).Trim();

        if (p.ExitCode != 0)
        {
            _log.Error($"tscon failed with exit code {p.ExitCode}: {output}");
            return $"tscon failed (exit {p.ExitCode}): {output}";
        }

        _log.Info($"Session {target.Id} moved to console");
        return null;
    }

    /// <summary>
    /// Runs until cancelled. When a Remote Desktop session of the allowed user is left disconnected (the
    /// window was closed, or the connection dropped), it is moved back to the host PC's own screen and
    /// locked at once. The host then is in the same state as after Start → Lock: signing in, at the PC or
    /// through Moonlight from any device, is a plain unlock, so Apollo keeps running and a stream survives.
    /// If the lock can't be confirmed, the session is disconnected again: the screen is never left open.
    /// </summary>
    public async Task RunReturnLoopAsync(ClipboardHost sessionHelper, CancellationToken ct)
    {
        var watch = new ReturnWatch();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                await _moveLock.WaitAsync(ct);
                try
                {
                    var now = DateTime.UtcNow;
                    int? preparedId = _prepared is { } prep && now - prep.At < PrepareWindow ? prep.Id : null;
                    var target = watch.Step(Enumerate(), ConsoleSessionId(), IsAllowed, preparedId, now);
                    if (target is not null) await ReturnLockedAsync(target, sessionHelper, ct);
                }
                finally
                {
                    _moveLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"Return-to-screen check failed: {ex.Message}");
            }
        }
    }

    /// <summary>Caller holds <see cref="_moveLock"/>.</summary>
    private async Task ReturnLockedAsync(SessionInfo target, ClipboardHost sessionHelper, CancellationToken ct)
    {
        if (_dryRun)
        {
            _log.Info($"[dry-run] Remote Desktop left session {target.Id} ({target.User}) disconnected: " +
                      $"would run 'tscon {target.Id} /dest:console' and lock");
            return;
        }

        _log.Info($"Remote Desktop left session {target.Id} ({target.User}) disconnected: returning it to the screen, locked");
        if (await RunTsconAsync(target, ct) is not null) return; // still disconnected, so still locked

        // The session is on the screen and open until the lock lands: lock right away, and no matter what
        // goes wrong from here, end with the session either locked or disconnected again.
        var locked = false;
        try
        {
            for (var i = 0; i < 30 && ConsoleSessionId() != target.Id; i++) await Task.Delay(100, ct);
            locked = (await LockCoreAsync(sessionHelper, ct)).Locked;
        }
        finally
        {
            if (!locked && IsLocked(target.Id) != true)
            {
                _log.Warn($"Could not confirm the lock of session {target.Id}; disconnecting it again.");
                WTSDisconnectSession(IntPtr.Zero, target.Id, false);
            }
        }
    }

    /// <summary>
    /// Locks the host PC's screen. First the normal Windows lock inside your session (like Start → Lock):
    /// the session stays on the screen, so a Moonlight stream survives signing in again. If that doesn't
    /// work, it falls back to disconnecting the session, which also locks but makes Apollo end the stream
    /// when you sign in.
    /// </summary>
    public async Task<LockResultDto> LockAsync(ClipboardHost sessionHelper, CancellationToken ct)
    {
        await _moveLock.WaitAsync(ct);
        try
        {
            return await LockCoreAsync(sessionHelper, ct);
        }
        finally
        {
            _moveLock.Release();
        }
    }

    /// <summary>Caller holds <see cref="_moveLock"/>.</summary>
    private async Task<LockResultDto> LockCoreAsync(ClipboardHost sessionHelper, CancellationToken ct)
    {
        {
            var consoleId = ConsoleSessionId();
            var console = Enumerate().FirstOrDefault(s => s.Id == consoleId);
            if (console is not { State: "Active" } || string.IsNullOrEmpty(console.User))
                return new LockResultDto(false, "Nobody is signed in on the host PC's screen; it is already locked.");

            if (IsLocked(consoleId) == true)
                return new LockResultDto(false, $"The host PC is already locked ({console.User}).");

            if (_dryRun)
            {
                _log.Info($"[dry-run] would lock console session {consoleId} ({console.User})");
                return new LockResultDto(false, $"Dry run: would lock session {consoleId} ({console.User}).");
            }

            // 1) Normal lock inside the session.
            try
            {
                await sessionHelper.LockWorkstationAsync(ct);
                for (var i = 0; i < 12; i++) // LockWorkStation returns before the lock screen is up
                {
                    if (IsLocked(consoleId) == true)
                    {
                        _log.Info($"Locked (normal lock): console session {consoleId} ({console.User})");
                        return new LockResultDto(true, $"Host PC locked ({console.User}).");
                    }
                    await Task.Delay(250, ct);
                }
                _log.Warn("Normal lock was requested but the session doesn't report locked; disconnecting instead.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn($"Normal lock failed ({ex.Message}); disconnecting the session instead.");
            }

            // 2) Fallback: disconnect the session from the screen. Still locked, never left open.
            if (!WTSDisconnectSession(IntPtr.Zero, consoleId, false))
            {
                var err = Marshal.GetLastWin32Error();
                _log.Error($"WTSDisconnectSession({consoleId}) failed: {err}");
                return new LockResultDto(false, $"Could not lock (error {err}).");
            }

            _log.Info($"Locked (disconnected): console session {consoleId} ({console.User})");
            return new LockResultDto(true, $"Host PC locked ({console.User}).");
        }
    }

    private SessionInfo? ActiveRdp(IReadOnlyList<SessionInfo> sessions) =>
        sessions.FirstOrDefault(s =>
            s.State == "Active" &&
            s.Station.StartsWith("RDP-Tcp#", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(s.User) &&
            IsAllowed(s.User));

    private static bool StreamHostRunning()
    {
        foreach (var name in new[] { "sunshine", "apollo" })
        {
            var procs = Process.GetProcessesByName(name);
            var any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            if (any) return true;
        }
        return false;
    }

    private static int ConsoleSessionId()
    {
        var id = WTSGetActiveConsoleSessionId();
        return id == 0xFFFFFFFF ? -1 : (int)id;
    }

    public static IReadOnlyList<SessionInfo> Enumerate()
    {
        var list = new List<SessionInfo>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "WTSEnumerateSessions failed");

        try
        {
            var size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(buffer + i * size);
                if (info.SessionId == 0) continue; // services session

                var station = Marshal.PtrToStringUni(info.pWinStationName) ?? "";
                var user = QueryString(info.SessionId, WTS_INFO_CLASS.WTSUserName);
                var domain = QueryString(info.SessionId, WTS_INFO_CLASS.WTSDomainName);
                var fullUser = string.IsNullOrEmpty(user) ? null
                    : string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";

                list.Add(new SessionInfo(info.SessionId, station, info.State.ToString(), fullUser));
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
        return list;
    }

    private static string? QueryString(int sessionId, WTS_INFO_CLASS cls)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, cls, out var buf, out _)) return null;
        try
        {
            return Marshal.PtrToStringUni(buf);
        }
        finally
        {
            WTSFreeMemory(buf);
        }
    }

    // ---- P/Invoke ----

    private enum WTS_CONNECTSTATE_CLASS
    {
        Active, Connected, ConnectQuery, Shadow, Disconnected, Idle, Listen, Reset, Down, Init,
    }

    private enum WTS_INFO_CLASS
    {
        WTSUserName = 5,
        WTSDomainName = 7,
        WTSSessionInfoEx = 25,
    }

    private const int WTS_SESSIONSTATE_LOCK = 0;
    private const int WTS_SESSIONSTATE_UNLOCK = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public int SessionId;
        public IntPtr pWinStationName;
        public WTS_CONNECTSTATE_CLASS State;
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSEnumerateSessions(IntPtr hServer, int reserved, int version,
        out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId,
        WTS_INFO_CLASS infoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSDisconnectSession(IntPtr hServer, int sessionId, bool wait);
}
