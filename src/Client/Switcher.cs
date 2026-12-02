using System.Diagnostics;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Client;

/// <summary>Work mode (Remote Desktop on all monitors) and Play mode (Moonlight), plus the handover between them.</summary>
public sealed class Switcher
{
    private readonly ClientConfig _cfg;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private Process? _rdp;

    public Switcher(ClientConfig cfg) => _cfg = cfg;

    /// <summary>When RemoteSwitch itself last closed Moonlight (Work, Play restart, Lock). Auto-lock ignores those.</summary>
    public DateTime LastSelfMoonlightClose { get; private set; } = DateTime.MinValue;

    /// <summary>
    /// Locks the home PC after the user quit Moonlight. Skipped while a switch is in progress.
    /// Returns the result, or null when skipped.
    /// </summary>
    public async Task<LockResultDto?> AutoLockAsync()
    {
        if (!await _busy.WaitAsync(0)) return null;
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
    public async Task<string> WorkAsync(IProgress<string>? progress = null)
    {
        await EnterAsync();
        try
        {
            _cfg.RequireHost();
            if (await CloseMoonlightAsync())
                progress?.Report("Closed Moonlight.");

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

            ClientLog.Write($"Work: launching mstsc {string.Join(' ', psi.ArgumentList)}");
            _rdp = Process.Start(psi) ?? throw new SwitchException("Could not start Remote Desktop (mstsc.exe).");

            return _cfg.RdpUseAllMonitors
                ? "Work mode: Remote Desktop on all monitors."
                : "Work mode: Remote Desktop.";
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Hand the home session back to its own screen, then stream it with Moonlight.</summary>
    public async Task<string> PlayAsync(string? app = null, IProgress<string>? progress = null)
    {
        app = string.IsNullOrWhiteSpace(app) ? _cfg.DefaultPlayApp : app.Trim();

        await EnterAsync();
        try
        {
            if (!File.Exists(_cfg.MoonlightPath))
                throw new SwitchException($"Moonlight not found at {_cfg.MoonlightPath}. Fix the path in Settings.");

            using var agent = new AgentClient(_cfg);
            var before = await agent.GetStatusAsync();

            progress?.Report("Handing the home session back to its screen…");
            var result = await agent.ToConsoleAsync();
            ClientLog.Write($"Play: to-console -> moved={result.Moved} already={result.AlreadyOnConsole} ({result.Reason})");

            if (result.Moved)
            {
                // The Remote Desktop window here now only shows "disconnected"; close it.
                CloseRemoteDesktopWindows();
                await WaitForConsoleAsync(agent);
                await Task.Delay(1500); // let the streaming host pick up the console display
            }
            else if (!result.AlreadyOnConsole && !result.NeedsSignIn && !before.DryRun)
            {
                throw new SwitchException(result.Reason);
            }

            await CloseMoonlightAsync();
            LaunchMoonlight(app);
            return result.NeedsSignIn
                ? $"Play mode: streaming \"{app}\". Sign in on the lock screen in Moonlight."
                : $"Play mode: streaming \"{app}\" with Moonlight.";
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Close Moonlight and lock the home PC's screen.</summary>
    public async Task<string> LockHomeAsync()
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

    /// <summary>Open Moonlight's normal window without touching the home session.</summary>
    public void OpenMoonlight()
    {
        if (!File.Exists(_cfg.MoonlightPath))
            throw new SwitchException($"Moonlight not found at {_cfg.MoonlightPath}.");
        Process.Start(new ProcessStartInfo(_cfg.MoonlightPath) { UseShellExecute = false });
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
            $"Home PC: {s.Machine}{(s.DryRun ? "  (agent in DRY-RUN/dev mode)" : "")}",
            s.ConsoleHasUser
                ? $"Own screen: signed in ({s.ConsoleUser}), ready for Moonlight"
                : "Own screen: nobody signed in / locked",
            s.RdpActive
                ? $"Remote Desktop: active (session {s.RdpSessionId}, {s.RdpUser})"
                : "Remote Desktop: not active",
            s.StreamHostRunning ? "Apollo/Sunshine: running" : "Apollo/Sunshine: NOT running",
        };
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
        throw new SwitchException("The home session did not reach its own screen within 15 s.");
    }

    private void LaunchMoonlight(string app)
    {
        var psi = new ProcessStartInfo(_cfg.MoonlightPath) { UseShellExecute = false };
        psi.ArgumentList.Add("stream");
        psi.ArgumentList.Add(_cfg.EffectiveMoonlightHost);
        psi.ArgumentList.Add(app);
        foreach (var a in SplitArgs(_cfg.MoonlightExtraArgs)) psi.ArgumentList.Add(a);

        ClientLog.Write($"Play: launching Moonlight stream {_cfg.EffectiveMoonlightHost} \"{app}\" {_cfg.MoonlightExtraArgs}");
        Process.Start(psi);
    }

    /// <summary>Closes Moonlight if it runs. Returns true if something was closed.</summary>
    private async Task<bool> CloseMoonlightAsync()
    {
        var procs = Process.GetProcessesByName("Moonlight");
        if (procs.Length == 0) return false;

        LastSelfMoonlightClose = DateTime.UtcNow;

        foreach (var p in procs)
        {
            using (p)
            {
                try
                {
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
        LastSelfMoonlightClose = DateTime.UtcNow;
        ClientLog.Write("Closed Moonlight");
        return true;
    }

    /// <summary>Closes Remote Desktop windows connected to the home PC (only called after the session was moved).</summary>
    private void CloseRemoteDesktopWindows()
    {
        try
        {
            if (_rdp is { HasExited: false }) _rdp.Kill();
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
                        p.Kill();
                }
                catch (InvalidOperationException) { }
            }
        }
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
