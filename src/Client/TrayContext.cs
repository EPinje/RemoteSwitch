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
    private bool _moonlightWasRunning;
    private readonly Icon _icon;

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
        _tray.DoubleClick += (_, _) => _ = RunAsync(() => _switcher.WorkAsync(Progress()));
        _clipboard = new ClipboardSync(cfg, Notify);
        _moonlightWasRunning = MoonlightRunning();
        _moonlightWatch.Tick += async (_, _) => await WatchMoonlightAsync();
        _moonlightWatch.Start();
        BuildMenu();

        if (cfg.Hotkeys)
        {
            _hotkeys = new HotkeyWindow();
            var w = _hotkeys.RegisterCtrlAlt(Keys.W, () => _ = RunAsync(() => _switcher.WorkAsync(Progress())));
            var p = _hotkeys.RegisterCtrlAlt(Keys.P, () => _ = RunAsync(() => _switcher.PlayAsync(null, Progress())));
            var l = _hotkeys.RegisterCtrlAlt(Keys.L, () => _ = RunAsync(_switcher.LockHomeAsync));
            if (!w || !p || !l)
                Notify("Some hotkeys are taken by another app (Ctrl+Alt+W / P / L).", ToolTipIcon.Warning);
        }

        if (!cfg.HasHost || !cfg.HasToken)
        {
            Notify("Enter the home PC's Tailscale address and the agent token in Settings.", ToolTipIcon.Info);
            ShowSettings();
        }
        else
        {
            Notify("RemoteSwitch is running. Ctrl+Alt+W = Work, Ctrl+Alt+P = Play, Ctrl+Alt+L = Lock home PC.", ToolTipIcon.Info);
        }
    }

    private void BuildMenu()
    {
        var m = _tray.ContextMenuStrip!;
        m.Items.Clear();

        var work = new ToolStripMenuItem("Work — Remote Desktop" + (_cfg.RdpUseAllMonitors ? " (all monitors)" : ""))
        {
            ShortcutKeyDisplayString = _cfg.Hotkeys ? "Ctrl+Alt+W" : null,
            Font = new Font(m.Font, FontStyle.Bold),
        };
        work.Click += (_, _) => _ = RunAsync(() => _switcher.WorkAsync(Progress()));
        m.Items.Add(work);

        var play = new ToolStripMenuItem("Play — Moonlight");
        foreach (var app in _cfg.PlayApps)
        {
            var item = new ToolStripMenuItem(app)
            {
                ShortcutKeyDisplayString = _cfg.Hotkeys && app == _cfg.DefaultPlayApp ? "Ctrl+Alt+P" : null,
            };
            var name = app;
            item.Click += (_, _) => _ = RunAsync(() => _switcher.PlayAsync(name, Progress()));
            play.DropDownItems.Add(item);
        }
        m.Items.Add(play);

        var openMl = new ToolStripMenuItem("Open Moonlight (no handover)");
        openMl.Click += (_, _) => _ = RunAsync(() => { _switcher.OpenMoonlight(); return Task.FromResult("Opened Moonlight."); });
        m.Items.Add(openMl);

        var lockHome = new ToolStripMenuItem("Lock home PC")
        {
            ShortcutKeyDisplayString = _cfg.Hotkeys ? "Ctrl+Alt+L" : null,
        };
        lockHome.Click += (_, _) => _ = RunAsync(_switcher.LockHomeAsync);
        m.Items.Add(lockHome);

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

        var send = new ToolStripMenuItem("Send clipboard to home");
        send.Click += (_, _) => _ = RunAsync(_clipboard.SendNowAsync);
        m.Items.Add(send);

        var get = new ToolStripMenuItem("Get clipboard from home");
        get.Click += (_, _) => _ = RunAsync(_clipboard.GetNowAsync);
        m.Items.Add(get);

        m.Items.Add(new ToolStripSeparator());

        var status = new ToolStripMenuItem("Home status…");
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

    /// <summary>Locks the home PC when the user quits Moonlight (not when RemoteSwitch closed it to switch).</summary>
    private async Task WatchMoonlightAsync()
    {
        var running = MoonlightRunning();
        var justClosed = _moonlightWasRunning && !running;
        _moonlightWasRunning = running;

        if (!justClosed || !_cfg.LockWhenMoonlightCloses || !_cfg.HasToken) return;

        // Grace period: a switch (from this app or a --play shortcut) restarts Moonlight within seconds.
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (MoonlightRunning()) return;
        if (DateTime.UtcNow - _switcher.LastSelfMoonlightClose < TimeSpan.FromSeconds(20)) return;

        try
        {
            var r = await _switcher.AutoLockAsync();
            if (r is { Locked: true }) Notify("Moonlight closed: home PC locked.", ToolTipIcon.Info);
        }
        catch (SwitchException ex)
        {
            ClientLog.Write("Auto-lock failed: " + ex.Message);
            Notify("Moonlight closed, but the home PC could not be locked: " + ex.Message, ToolTipIcon.Warning);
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
            MessageBox.Show(Switcher.Describe(s), "RemoteSwitch — home status", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (SwitchException ex)
        {
            MessageBox.Show(ex.Message, "RemoteSwitch — home status", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
