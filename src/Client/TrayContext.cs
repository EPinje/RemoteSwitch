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
    private HashSet<int> _moonlightPids = new();
    private bool _checkingSignIn;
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
        _moonlightPids = MoonlightPids();
        _moonlightWatch.Tick += async (_, _) => await WatchMoonlightAsync();
        _moonlightWatch.Start();
        BuildMenu();

        if (cfg.Hotkeys)
        {
            _hotkeys = new HotkeyWindow();
            var r = _hotkeys.RegisterCtrlAlt(Keys.R, () => _ = RunAsync(() => _switcher.RemoteDesktopAsync(Progress())));
            var m = _hotkeys.RegisterCtrlAlt(Keys.M, () => _ = RunAsync(() => _switcher.MoonlightAsync(null, Progress())));
            var l = _hotkeys.RegisterCtrlAlt(Keys.L, () => _ = RunAsync(_switcher.LockHostAsync));
            if (!r || !m || !l)
                Notify("Some hotkeys are taken by another app (Ctrl+Alt+R / M / L).", ToolTipIcon.Warning);
        }

        if (!cfg.HasHost || !cfg.HasToken)
        {
            Notify("Enter the host PC's Tailscale address and the agent token in Settings.", ToolTipIcon.Info);
            ShowSettings();
        }
        else
        {
            Notify("RemoteSwitch is running. Ctrl+Alt+R = Remote Desktop, Ctrl+Alt+M = Moonlight, Ctrl+Alt+L = Lock host PC.", ToolTipIcon.Info);
        }
    }

    private void BuildMenu()
    {
        var m = _tray.ContextMenuStrip!;
        m.Items.Clear();

        var rdp = new ToolStripMenuItem("Remote Desktop" + (_cfg.RdpUseAllMonitors ? " (all monitors)" : ""))
        {
            ShortcutKeyDisplayString = _cfg.Hotkeys ? "Ctrl+Alt+R" : null,
            Font = new Font(m.Font, FontStyle.Bold),
        };
        rdp.Click += (_, _) => _ = RunAsync(() => _switcher.RemoteDesktopAsync(Progress()));
        m.Items.Add(rdp);

        var moonlight = new ToolStripMenuItem("Moonlight");
        foreach (var app in _cfg.PlayApps)
        {
            var item = new ToolStripMenuItem(app)
            {
                ShortcutKeyDisplayString = _cfg.Hotkeys && app == _cfg.DefaultPlayApp ? "Ctrl+Alt+M" : null,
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
            ShortcutKeyDisplayString = _cfg.Hotkeys ? "Ctrl+Alt+L" : null,
        };
        lockHost.Click += (_, _) => _ = RunAsync(_switcher.LockHostAsync);
        m.Items.Add(lockHost);

        m.Items.Add(new ToolStripSeparator());

        var sync = new ToolStripMenuItem("Clipboard sync while streaming")
        {
            Checked = _cfg.ClipboardSync,
            CheckOnClick = true,
            ToolTipText = _clipboard.Active ? "Active now (Moonlight is running)" : "Starts when Moonlight runs",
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
        // Compare process ids, not just "is it running": a quick quit-and-restart between two checks
        // would otherwise look like nothing happened.
        var pids = MoonlightPids();
        var running = pids.Count > 0;
        var justClosed = _moonlightPids.Any(id => !pids.Contains(id));
        _moonlightPids = pids;

        // A stream that started at the lock screen: notice the moment you sign in.
        if (running && _switcher.StreamStartedAtSignIn && _switcher.SignedInAt is null)
            await CheckSignInAsync();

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

        if (!_cfg.LockWhenMoonlightCloses || !_cfg.HasToken) return;

        // RemoteSwitch closed Moonlight itself (switching to Remote Desktop, restarting, Lock): no auto-lock.
        if (DateTime.UtcNow - _switcher.LastSelfMoonlightClose < TimeSpan.FromSeconds(20)) return;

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

    private static HashSet<int> MoonlightPids()
    {
        var procs = System.Diagnostics.Process.GetProcessesByName("Moonlight");
        var ids = procs.Select(p => p.Id).ToHashSet();
        foreach (var p in procs) p.Dispose();
        return ids;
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
                Notify("Settings saved.", ToolTipIcon.Info);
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
