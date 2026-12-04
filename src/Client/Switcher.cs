using System.Diagnostics;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Client;

/// <summary>Remote Desktop (all monitors) and Moonlight streaming to the host PC, plus the handover between them.</summary>
public sealed class Switcher
{
    private readonly ClientConfig _cfg;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private Process? _rdp;

    public Switcher(ClientConfig cfg) => _cfg = cfg;

    /// <summary>The app the last Moonlight stream was started with.</summary>
    public string? LastMoonlightApp { get; private set; }

    /// <summary>The last stream started at the host's lock screen (nobody signed in yet).</summary>
    public bool StreamStartedAtSignIn { get; private set; }

    /// <summary>When RemoteSwitch noticed that you signed in during that stream; null until then.</summary>
    public DateTime? SignedInAt { get; private set; }

    public void MarkSignedIn() => SignedInAt ??= DateTime.UtcNow;

    public void ClearSignIn()
    {
        StreamStartedAtSignIn = false;
        SignedInAt = null;
    }

    /// <summary>True when someone is signed in on the host's own screen.</summary>
    public async Task<bool> HostSignedInAsync()
    {
        using var agent = new AgentClient(_cfg);
        var s = await agent.GetStatusAsync();
        return s.ConsoleHasUser && !s.ConsoleLocked;
    }

    /// <summary>
    /// Locks the host PC after the user quit Moonlight. If a switch is in progress (e.g. you already started
    /// Moonlight again), it waits for it and locks afterwards. Returns the result, or null if it gave up.
    /// </summary>
    public async Task<LockResultDto?> AutoLockAsync()
    {
        if (!await _busy.WaitAsync(TimeSpan.FromSeconds(30))) return null;
        try
        {
            using var agent = new AgentClient(_cfg);
            var r = await agent.LockAsync();
            ClientLog.Write($"Auto-lock after Moonlight closed: locked={r.Locked} ({r.Reason})");
            return r;
        }
        finally
        {
            _busy.Release();
        }
    }

    public static string MstscPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe");

    /// <summary>Close Moonlight and open Remote Desktop across all monitors.</summary>
    public async Task<string> RemoteDesktopAsync(IProgress<string>? progress = null)
    {
        await EnterAsync();
        try
        {
            _cfg.RequireHost();
            if (await CloseMoonlightAsync())
            {
                progress?.Report("Closed Moonlight.");
                await EndStreamQuietlyAsync(); // the stream ended on purpose: the host must not lock itself
            }

            var psi = new ProcessStartInfo(MstscPath) { UseShellExecute = false };
            if (_cfg.RdpUseFile)
            {
                // Generated .rdp file: Windows shows its "Unknown publisher" warning every time.
                psi.ArgumentList.Add(_cfg.WriteRdpFile());
            }
            else
            {
                // Direct launch: no .rdp file, so no publisher warning; settings come from Default.rdp.
                _cfg.PrepareDirectLaunch();
                psi.ArgumentList.Add("/v:" + _cfg.HostAddress);
                if (_cfg.RdpUseAllMonitors) psi.ArgumentList.Add("/multimon");
            }

            ClientLog.Write($"Remote Desktop: launching mstsc {string.Join(' ', psi.ArgumentList)}");
            _rdp = Process.Start(psi) ?? throw new SwitchException("Could not start Remote Desktop (mstsc.exe).");

            return _cfg.RdpUseAllMonitors
                ? "Remote Desktop on all monitors."
                : "Remote Desktop started.";
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Hand the host session back to its own screen, then stream it with Moonlight.</summary>
    public async Task<string> MoonlightAsync(string? app = null, IProgress<string>? progress = null)
    {
        app = string.IsNullOrWhiteSpace(app) ? _cfg.DefaultPlayApp : app.Trim();

        await EnterAsync();
        try
        {
            if (!File.Exists(_cfg.MoonlightPath))
                throw new SwitchException($"Moonlight not found at {_cfg.MoonlightPath}. Fix the path in Settings.");

            using var agent = new AgentClient(_cfg);
            var before = await agent.GetStatusAsync();

            progress?.Report("Handing the host session back to its screen…");

            // Quiet handover: let the agent remember the live Remote Desktop session, then close the
            // Remote Desktop window here first, so it never shows "another connection was made".
            // An older agent returns null; then the window is closed after the move, as before.
            var prepared = await agent.PrepareToConsoleAsync();
            var closedFirst = false;
            if (prepared?.RdpSessionId is not null && CloseRemoteDesktopWindows())
            {
                closedFirst = true;
                await Task.Delay(700); // let the host register the disconnect
            }

            var result = await agent.ToConsoleAsync();
            ClientLog.Write($"Moonlight: to-console -> moved={result.Moved} already={result.AlreadyOnConsole} " +
                            $"closedFirst={closedFirst} ({result.Reason})");

            if (result.Moved)
            {
                // Without the quiet handover the Remote Desktop window now only shows "disconnected"; close it.
                if (!closedFirst) CloseRemoteDesktopWindows();
                await WaitForConsoleAsync(agent);
                await Task.Delay(1500); // let the streaming host pick up the console display
            }
            else if (!result.AlreadyOnConsole && !result.NeedsSignIn && !before.DryRun)
            {
                throw new SwitchException(result.Reason);
            }

            await CloseMoonlightAsync();
            LaunchMoonlight(app);
            LastMoonlightApp = app;
            StreamStartedAtSignIn = result.NeedsSignIn;
            SignedInAt = null;
            return result.NeedsSignIn || (result.AlreadyOnConsole && before.ConsoleLocked)
                ? $"Moonlight: streaming \"{app}\". Sign in on the lock screen."
                : $"Moonlight: streaming \"{app}\".";
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Close Moonlight and lock the host PC's screen.</summary>
    public async Task<string> LockHostAsync()
    {
        await EnterAsync();
        try
        {
            await CloseMoonlightAsync();
            using var agent = new AgentClient(_cfg);
            var r = await agent.LockAsync();
            ClientLog.Write($"Lock: locked={r.Locked} ({r.Reason})");
            return r.Reason;
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Open Moonlight's normal window without touching the host session.</summary>
    public void OpenMoonlight()
    {
        if (!File.Exists(_cfg.MoonlightPath))
            throw new SwitchException($"Moonlight not found at {_cfg.MoonlightPath}.");
        using var p = Process.Start(new ProcessStartInfo(_cfg.MoonlightPath) { UseShellExecute = false });
        if (p is not null) StreamState.MarkStarted(p);
    }

    /// <summary>Tells the agent that a stream is still running (see StreamLease on the agent).</summary>
    public async Task<bool> KeepAliveAsync()
    {
        using var agent = new AgentClient(_cfg);
        return await agent.KeepAliveAsync();
    }

    /// <summary>Tells the agent the stream ended on purpose. Failures are only logged.</summary>
    public async Task EndStreamQuietlyAsync()
    {
        try
        {
            using var agent = new AgentClient(_cfg);
            await agent.EndStreamAsync();
        }
        catch (SwitchException ex)
        {
            ClientLog.Write("Could not tell the host the stream ended: " + ex.Message);
        }
    }

    public async Task<StatusDto> StatusAsync()
    {
        using var agent = new AgentClient(_cfg);
        return await agent.GetStatusAsync();
    }

    public static string Describe(StatusDto s)
    {
        var lines = new List<string>
        {
            $"Host PC: {s.Machine}{(s.DryRun ? "  (agent in DRY-RUN/dev mode)" : "")}",
            !s.ConsoleHasUser
                ? "Own screen: nobody signed in"
                : s.ConsoleLocked
                    ? $"Own screen: locked ({s.ConsoleUser}); sign in through Moonlight"
                    : $"Own screen: signed in ({s.ConsoleUser}), ready for Moonlight",
            s.RdpActive
                ? $"Remote Desktop: active (session {s.RdpSessionId}, {s.RdpUser})"
                : "Remote Desktop: not active",
            s.StreamHostRunning ? "Apollo/Sunshine: running" : "Apollo/Sunshine: NOT running",
            $"Agent version: {s.AgentVersion ?? "older than 0.4.0"}   (this app: {Protocol.Version})",
        };
        if (s.AgentVersion != Protocol.Version)
            lines.Add("The agent and this app are different versions: update the older one.");
        var signedIn = s.Sessions.FirstOrDefault(x => !string.IsNullOrEmpty(x.User))?.User;
        if (s.AllowedUser is not null && signedIn is not null &&
            !s.Sessions.Any(x => UserNames.Matches(s.AllowedUser, x.User)))
            lines.Add($"The agent only serves \"{s.AllowedUser}\", but the user signed in is {signedIn}: " +
                      "rerun install-agent.ps1 -User NAME on the host PC.");
        if (s.AgentVersion is not null && s.AllowedUser is null)
            lines.Add("The agent serves ANY user: rerun install-agent.ps1 to limit it to one.");
        return string.Join(Environment.NewLine, lines);
    }

    private async Task EnterAsync()
    {
        if (!await _busy.WaitAsync(0))
            throw new SwitchException("Already switching, please wait a moment.");
    }

    private static async Task WaitForConsoleAsync(AgentClient agent)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(750);
            try
            {
                var s = await agent.GetStatusAsync();
                if (s.ConsoleHasUser && !s.RdpActive) return;
            }
            catch (SwitchException)
            {
                // the network can blip for a moment while the session moves
            }
        }
        throw new SwitchException("The host session did not reach its own screen within 15 s.");
    }

    private void LaunchMoonlight(string app)
    {
        var psi = new ProcessStartInfo(_cfg.MoonlightPath) { UseShellExecute = false };
        psi.ArgumentList.Add("stream");
        psi.ArgumentList.Add(_cfg.EffectiveMoonlightHost);
        psi.ArgumentList.Add(app);
        foreach (var a in SplitArgs(_cfg.MoonlightExtraArgs)) psi.ArgumentList.Add(a);

        ClientLog.Write($"Moonlight: launching stream {_cfg.EffectiveMoonlightHost} \"{app}\" {_cfg.MoonlightExtraArgs}");
        using var p = Process.Start(psi);
        if (p is not null) StreamState.MarkStarted(p);
    }

    /// <summary>Closes Moonlight if it runs. Returns true if something was closed.</summary>
    private async Task<bool> CloseMoonlightAsync()
    {
        var procs = Process.GetProcessesByName("Moonlight");
        if (procs.Length == 0) return false;

        foreach (var p in procs)
        {
            using (p)
            {
                try
                {
                    // Note it first, so the tray app knows this was not you quitting Moonlight.
                    StreamState.MarkSelfClosed(StreamState.KeyOf(p));
                    p.CloseMainWindow();
                    if (!await WaitExitAsync(p, TimeSpan.FromSeconds(5)))
                    {
                        p.Kill(entireProcessTree: true);
                        await WaitExitAsync(p, TimeSpan.FromSeconds(3));
                    }
                }
                catch (InvalidOperationException)
                {
                    // already gone
                }
            }
        }
        ClientLog.Write("Closed Moonlight");
        return true;
    }

    /// <summary>Closes Remote Desktop windows connected to the host PC. Returns true if one was closed.</summary>
    private bool CloseRemoteDesktopWindows()
    {
        var closed = false;
        try
        {
            if (_rdp is { HasExited: false })
            {
                _rdp.Kill();
                closed = true;
            }
        }
        catch (InvalidOperationException) { }
        _rdp = null;

        foreach (var p in Process.GetProcessesByName("mstsc"))
        {
            using (p)
            {
                try
                {
                    if (_cfg.HasHost && p.MainWindowTitle.Contains(_cfg.HostAddress, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill();
                        closed = true;
                    }
                }
                catch (InvalidOperationException) { }
            }
        }
        if (closed) ClientLog.Write("Closed Remote Desktop");
        return closed;
    }

    private static async Task<bool> WaitExitAsync(Process p, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Splits a command-line string, honouring double quotes.</summary>
    public static IEnumerable<string> SplitArgs(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) yield break;
        var cur = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in s)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (cur.Length > 0) { yield return cur.ToString(); cur.Clear(); }
                continue;
            }
            cur.Append(c);
        }
        if (cur.Length > 0) yield return cur.ToString();
    }
}
