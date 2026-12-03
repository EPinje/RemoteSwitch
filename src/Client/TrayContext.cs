using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace RemoteSwitch.Client;

/// <summary>The tray icon, its menu and the global hotkeys.</summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly ClientConfig _cfg;
    private readonly Switcher _switcher;
    private readonly NotifyIcon _tray;
    private readonly HotkeyWindow? _hotkeys;
    private readonly ClipboardSync _clipboard;
    private readonly System.Windows.Forms.Timer _moonlightWatch = new() { Interval = 2000 };
    private HashSet<string> _moonlight = new();   // running Moonlight processes, as StreamState keys
    private bool _checkingSignIn;
    private int _ticks;
    private bool _agentHasLease = true;           // false once an older agent answered "unknown" to a keepalive
    private bool _keepAliveBusy;
    private readonly Icon _icon;

    /// <summary>If the host ends the stream within this time after you signed in, RemoteSwitch reconnects.</summary>
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(45);

    public TrayContext(ClientConfig cfg)
    {
        _cfg = cfg;
        _switcher = new Switcher(cfg);
        _icon = MakeIcon();

        _tray = new NotifyIcon
        {
            Icon = _icon,
            Text = "RemoteSwitch",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        _tray.DoubleClick += (_, _) => _ = RunAsync(() => _switcher.RemoteDesktopAsync(Progress()));
        _clipboard = new ClipboardSync(cfg, Notify);
        _moonlight = StreamState.RunningMoonlight();
        _moonlightWatch.Tick += async (_, _) => await WatchMoonlightAsync();
        _moonlightWatch.Start();
        BuildMenu();

        var failed = new List<string>();
        if (cfg.Hotkeys)
        {
            _hotkeys = new HotkeyWindow();
            if (!_hotkeys.Register(cfg.HotkeyRemoteDesktop, () => _ = RunAsync(() => _switcher.RemoteDesktopAsync(Progress()))))
                failed.Add(cfg.HotkeyRemoteDesktop);
            if (!_hotkeys.Register(cfg.HotkeyMoonlight, () => _ = RunAsync(() => _switcher.MoonlightAsync(null, Progress()))))
                failed.Add(cfg.HotkeyMoonlight);
            if (!_hotkeys.Register(cfg.HotkeyLock, () => _ = RunAsync(_switcher.LockHostAsync)))
                failed.Add(cfg.HotkeyLock);
        }

        if (!cfg.HasHost || !cfg.HasToken)
        {
            Notify("Enter the host PC's Tailscale address and the agent token in Settings.", ToolTipIcon.Info);
            ShowSettings();
        }
        else if (failed.Count > 0)
        {
            Notify($"These hotkeys could not be set (taken by another app, or not understood): {string.Join(", ", failed)}. " +
                   "Change them in Settings.", ToolTipIcon.Warning);
        }
        else
        {
            Notify($"RemoteSwitch {RemoteSwitch.Shared.Protocol.Version} is running. {HotkeySummary()}", ToolTipIcon.Info);
        }
    }

    private string? Shown(string hotkey) => _cfg.Hotkeys && !string.IsNullOrWhiteSpace(hotkey) ? hotkey.Trim() : null;

    private string HotkeySummary()
    {
        var parts = new List<string>();
        if (Shown(_cfg.HotkeyRemoteDesktop) is { } r) parts.Add($"{r} = Remote Desktop");
        if (Shown(_cfg.HotkeyMoonlight) is { } m) parts.Add($"{m} = Moonlight");
        if (Shown(_cfg.HotkeyLock) is { } l) parts.Add($"{l} = Lock host PC");
        return parts.Count > 0 ? string.Join(", ", parts) + "." : "Right-click the tray icon for the menu.";
    }

    private void BuildMenu()
    {
        var m = _tray.ContextMenuStrip!;
        m.Items.Clear();

        var rdp = new ToolStripMenuItem("Remote Desktop" + (_cfg.RdpUseAllMonitors ? " (all monitors)" : ""))
        {
            ShortcutKeyDisplayString = Shown(_cfg.HotkeyRemoteDesktop),
            Font = new Font(m.Font, FontStyle.Bold),
        };
        rdp.Click += (_, _) => _ = RunAsync(() => _switcher.RemoteDesktopAsync(Progress()));
        m.Items.Add(rdp);

        var moonlight = new ToolStripMenuItem("Moonlight");
        foreach (var app in _cfg.PlayApps)
        {
            var item = new ToolStripMenuItem(app)
            {
                ShortcutKeyDisplayString = app == _cfg.DefaultPlayApp ? Shown(_cfg.HotkeyMoonlight) : null,
            };
            var name = app;
            item.Click += (_, _) => _ = RunAsync(() => _switcher.MoonlightAsync(name, Progress()));
            moonlight.DropDownItems.Add(item);
        }
        m.Items.Add(moonlight);

        var openMl = new ToolStripMenuItem("Open Moonlight (no handover)");
        openMl.Click += (_, _) => _ = RunAsync(() => { _switcher.OpenMoonlight(); return Task.FromResult("Opened Moonlight."); });
        m.Items.Add(openMl);

        var lockHost = new ToolStripMenuItem("Lock host PC")
        {
            ShortcutKeyDisplayString = Shown(_cfg.HotkeyLock),
        };
        lockHost.Click += (_, _) => _ = RunAsync(_switcher.LockHostAsync);
        m.Items.Add(lockHost);

        m.Items.Add(new ToolStripSeparator());

        var sync = new ToolStripMenuItem("Clipboard sync while streaming")
        {
            Checked = _cfg.ClipboardSync,
            CheckOnClick = true,
            ToolTipText = _clipboard.Active ? "Active now (streaming)" : "Starts when RemoteSwitch starts Moonlight",
        };
        sync.CheckedChanged += (_, _) =>
        {
            _cfg.ClipboardSync = sync.Checked;
            _cfg.Save();
            _clipboard.Reset();
        };
        m.Items.Add(sync);

        var send = new ToolStripMenuItem("Send clipboard to host");
        send.Click += (_, _) => _ = RunAsync(_clipboard.SendNowAsync);
        m.Items.Add(send);

        var get = new ToolStripMenuItem("Get clipboard from host");
        get.Click += (_, _) => _ = RunAsync(_clipboard.GetNowAsync);
        m.Items.Add(get);

        m.Items.Add(new ToolStripSeparator());

        var status = new ToolStripMenuItem("Host status…");
        status.Click += async (_, _) => await ShowStatusAsync();
        m.Items.Add(status);

        var settings = new ToolStripMenuItem("Settings…");
        settings.Click += (_, _) => ShowSettings();
        m.Items.Add(settings);

        var log = new ToolStripMenuItem("Open log");
        log.Click += (_, _) =>
        {
            if (File.Exists(ClientLog.PathName))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ClientLog.PathName) { UseShellExecute = true });
        };
        m.Items.Add(log);

        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem($"RemoteSwitch {RemoteSwitch.Shared.Protocol.Version}") { Enabled = false });
        var exit = new ToolStripMenuItem("Exit");
        exit.Click += (_, _) => ExitThread();
        m.Items.Add(exit);
    }

    /// <summary>
    /// Runs every 2 s. When Moonlight closes:
    /// - right after you signed in on the host's lock screen, the host ended the stream: reconnect once;
    /// - otherwise, if you quit Moonlight yourself: lock the host PC (when that setting is on).
    /// </summary>
    private async Task WatchMoonlightAsync()
    {
        // Compare the processes themselves, not just "is Moonlight running": a quick quit-and-restart
        // between two checks would otherwise look like nothing happened.
        var now = StreamState.RunningMoonlight();
        var gone = _moonlight.Where(k => !now.Contains(k)).ToList();
        _moonlight = now;
        var running = now.Count > 0;

        // While Moonlight runs, tell the host "still streaming". If this stops without a proper end
        // (this PC sleeps, loses its network, or this app is closed), the host locks itself.
        if (running && ++_ticks % (RemoteSwitch.Shared.Protocol.KeepAliveSeconds / 2) == 1)
            _ = KeepAliveAsync();
        if (!running) _ticks = 0;

        // A stream that started at the lock screen: notice the moment you sign in.
        if (running && _switcher.StreamStartedAtSignIn && _switcher.SignedInAt is null)
            await CheckSignInAsync();

        // Only processes that you closed count. The ones RemoteSwitch closed itself (switching to
        // Remote Desktop, restarting Moonlight, Lock) are noted in StreamState, also by one-shot commands.
        var justClosed = gone.Any(k => !StreamState.WasSelfClosed(k));
        if (!justClosed) return;

        if (_switcher.StreamStartedAtSignIn)
        {
            if (_switcher.SignedInAt is null) await CheckSignInAsync(); // the stream may end in the same second
            var signedInAt = _switcher.SignedInAt;
            _switcher.ClearSignIn();

            if (signedInAt is { } t && DateTime.UtcNow - t < ReconnectWindow)
            {
                ClientLog.Write($"Moonlight closed {(DateTime.UtcNow - t).TotalSeconds:0}s after sign-in: reconnecting");
                Notify("The host ended the stream after you signed in. Reconnecting…", ToolTipIcon.Info);
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (!MoonlightRunning())
                    await RunAsync(() => _switcher.MoonlightAsync(_switcher.LastMoonlightApp, Progress()));
                return;
            }
        }

        if (!_cfg.HasToken) return;
        if (!_cfg.LockWhenMoonlightCloses)
        {
            await _switcher.EndStreamQuietlyAsync(); // no auto-lock wanted: the host must not lock itself either
            return;
        }

        // You quit Moonlight: lock right away, even if you start it again a moment later.
        // You then sign in on the lock screen once; with the normal lock the stream continues.
        try
        {
            var r = await _switcher.AutoLockAsync();
            if (r is { Locked: true }) Notify("Moonlight closed: host PC locked.", ToolTipIcon.Info);
        }
        catch (SwitchException ex)
        {
            ClientLog.Write("Auto-lock failed: " + ex.Message);
            Notify("Moonlight closed, but the host PC could not be locked: " + ex.Message, ToolTipIcon.Warning);
        }
    }

    private async Task KeepAliveAsync()
    {
        if (_keepAliveBusy || !_agentHasLease || !_cfg.LockWhenMoonlightCloses || !_cfg.HasToken || !_cfg.HasHost) return;
        _keepAliveBusy = true;
        try
        {
            if (!await _switcher.KeepAliveAsync())
            {
                _agentHasLease = false;
                ClientLog.Write("The host agent is older than 0.4.0: it will not lock by itself if this PC goes away.");
            }
        }
        catch (SwitchException)
        {
            // Unreachable right now. If it stays that way, the host locks itself: that is the point.
        }
        finally
        {
            _keepAliveBusy = false;
        }
    }

    private async Task CheckSignInAsync()
    {
        if (_checkingSignIn) return;
        _checkingSignIn = true;
        try
        {
            if (await _switcher.HostSignedInAsync())
            {
                _switcher.MarkSignedIn();
                ClientLog.Write("Signed in on the host during the stream");
            }
        }
        catch (SwitchException)
        {
            // host briefly unreachable while the session changes; try again next tick
        }
        finally
        {
            _checkingSignIn = false;
        }
    }

    private static bool MoonlightRunning()
    {
        var procs = System.Diagnostics.Process.GetProcessesByName("Moonlight");
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    private IProgress<string> Progress() => new Progress<string>(msg => Notify(msg, ToolTipIcon.None));

    private async Task RunAsync(Func<Task<string>> action)
    {
        try
        {
            var msg = await action();
            _tray.Text = Truncate("RemoteSwitch — " + msg, 127);
            Notify(msg, ToolTipIcon.Info);
        }
        catch (SwitchException ex)
        {
            ClientLog.Write("Error: " + ex.Message);
            Notify(ex.Message, ToolTipIcon.Error);
        }
        catch (Exception ex)
        {
            ClientLog.Write("Unexpected: " + ex);
            Notify("Unexpected error: " + ex.Message, ToolTipIcon.Error);
        }
    }

    private async Task ShowStatusAsync()
    {
        try
        {
            var s = await _switcher.StatusAsync();
            MessageBox.Show(Switcher.Describe(s), "RemoteSwitch — host status", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (SwitchException ex)
        {
            MessageBox.Show(ex.Message, "RemoteSwitch — host status", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private SettingsForm? _settings;

    private void ShowSettings()
    {
        if (_settings is { IsDisposed: false })
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsForm(_cfg);
        _settings.FormClosed += (_, _) =>
        {
            if (_settings.DialogResult == DialogResult.OK)
            {
                _clipboard.Reset();
                _agentHasLease = true;
                if (!_cfg.LockWhenMoonlightCloses) _ = _switcher.EndStreamQuietlyAsync();
                Notify("Settings saved. Changed hotkeys apply after restarting RemoteSwitch.", ToolTipIcon.Info);
            }
            _settings = null;
        };
        _settings.Show();
    }

    private void Notify(string text, ToolTipIcon icon)
    {
        _tray.BalloonTipTitle = "RemoteSwitch";
        _tray.BalloonTipText = text;
        _tray.BalloonTipIcon = icon;
        _tray.ShowBalloonTip(4000);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    protected override void ExitThreadCore()
    {
        _hotkeys?.Dispose();
        _moonlightWatch.Dispose();
        _clipboard.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _icon.Dispose();
        base.ExitThreadCore();
    }

    /// <summary>Draws a small two-screen icon so no image files are needed.</summary>
    private static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var back = new SolidBrush(Color.FromArgb(70, 110, 220));
            using var front = new SolidBrush(Color.FromArgb(40, 190, 140));
            using var edge = new Pen(Color.White, 2);
            g.FillRectangle(back, 2, 4, 18, 14);
            g.DrawRectangle(edge, 2, 4, 18, 14);
            g.FillRectangle(front, 12, 12, 18, 14);
            g.DrawRectangle(edge, 12, 12, 18, 14);
        }
        var h = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(h).Clone();
        }
        finally
        {
            DestroyIcon(h);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
