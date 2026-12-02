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

    public Sessions(FileLog log, bool dryRun, bool allowReattachDisconnected)
    {
        _log = log;
        _dryRun = dryRun;
        _allowReattach = allowReattachDisconnected;
    }

    public StatusDto GetStatus()
    {
        var sessions = Enumerate();
        var consoleId = ConsoleSessionId();
        var console = sessions.FirstOrDefault(s => s.Id == consoleId);
        var rdp = ActiveRdp(sessions);

        return new StatusDto(
            Machine: Environment.MachineName,
            ConsoleSessionId: consoleId,
            ConsoleUser: console?.User,
            ConsoleHasUser: console is { State: "Active" } && !string.IsNullOrEmpty(console.User),
            RdpActive: rdp is not null,
            RdpSessionId: rdp?.Id,
            RdpUser: rdp?.User,
            StreamHostRunning: StreamHostRunning(),
            Sessions: sessions,
            DryRun: _dryRun);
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
                : sessions.FirstOrDefault(s => s.State == "Disconnected" && !string.IsNullOrEmpty(s.User));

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

            var args = $"{target.Id} /dest:console";
            if (_dryRun)
            {
                _log.Info($"[dry-run] would run: tscon {args}");
                return new ToConsoleResultDto(false, false, $"Dry run: would run 'tscon {args}' for {target.User}.");
            }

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
                return new ToConsoleResultDto(false, false, $"tscon failed (exit {p.ExitCode}): {output}");
            }

            _log.Info($"Session {target.Id} moved to console");
            return new ToConsoleResultDto(true, false, $"Moved session {target.Id} ({target.User}) to the console.");
        }
        finally
        {
            _moveLock.Release();
        }
    }

    /// <summary>Locks the host PC's screen by disconnecting the signed-in console session (password/PIN needed to return).</summary>
    public async Task<LockResultDto> LockAsync(CancellationToken ct)
    {
        await _moveLock.WaitAsync(ct);
        try
        {
            var consoleId = ConsoleSessionId();
            var console = Enumerate().FirstOrDefault(s => s.Id == consoleId);
            if (console is not { State: "Active" } || string.IsNullOrEmpty(console.User))
                return new LockResultDto(false, "Nobody is signed in on the host PC's screen; it is already locked.");

            if (_dryRun)
            {
                _log.Info($"[dry-run] would disconnect console session {consoleId} ({console.User})");
                return new LockResultDto(false, $"Dry run: would lock session {consoleId} ({console.User}).");
            }

            if (!WTSDisconnectSession(IntPtr.Zero, consoleId, false))
            {
                var err = Marshal.GetLastWin32Error();
                _log.Error($"WTSDisconnectSession({consoleId}) failed: {err}");
                return new LockResultDto(false, $"Could not lock (error {err}).");
            }

            _log.Info($"Locked: disconnected console session {consoleId} ({console.User})");
            return new LockResultDto(true, $"Host PC locked ({console.User}).");
        }
        finally
        {
            _moveLock.Release();
        }
    }

    private static SessionInfo? ActiveRdp(IReadOnlyList<SessionInfo> sessions) =>
        sessions.FirstOrDefault(s =>
            s.State == "Active" &&
            s.Station.StartsWith("RDP-Tcp#", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(s.User));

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
    }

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
