namespace RemoteSwitch.Client;

/// <summary>Simple settings dialog, built in code.</summary>
public sealed class SettingsForm : Form
{
    private readonly ClientConfig _cfg;

    private readonly TextBox _host = new();
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535 };
    private readonly TextBox _token = new() { UseSystemPasswordChar = true };
    private readonly TextBox _mlHost = new();
    private readonly TextBox _mlPath = new();
    private readonly TextBox _apps = new();
    private readonly ComboBox _defaultApp = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _mlArgs = new();
    private readonly TextBox _rdpUser = new();
    private readonly CheckBox _allMonitors = new() { Text = "Use all my monitors", AutoSize = true };
    private readonly CheckBox _clipboard = new() { Text = "Share clipboard", AutoSize = true };
    private readonly CheckBox _rdpUseFile = new() { Text = "Open Remote Desktop from an .rdp file (shows Windows' publisher warning each time)", AutoSize = true };
    private readonly CheckBox _clipboardSync = new() { Text = "Sync clipboard text with the host PC while Moonlight is running", AutoSize = true };
    private readonly CheckBox _autoLock = new() { Text = "Lock the host PC when I quit Moonlight", AutoSize = true };
    private readonly CheckBox _syncAny = new() { Text = "Also sync the clipboard for a Moonlight I started myself (not through RemoteSwitch)", AutoSize = true };
    private readonly CheckBox _hotkeys = new() { Text = "Use global hotkeys (restart RemoteSwitch after changing them)", AutoSize = true };
    private readonly TextBox _hkRdp = new() { PlaceholderText = "e.g. Ctrl+Alt+R (empty = none)" };
    private readonly TextBox _hkMoonlight = new() { PlaceholderText = "e.g. Ctrl+Alt+M (empty = none)" };
    private readonly TextBox _hkLock = new() { PlaceholderText = "e.g. Ctrl+Alt+L (empty = none)" };
    private readonly Label _testResult = new() { AutoSize = true, MaximumSize = new Size(420, 0) };

    public SettingsForm(ClientConfig cfg)
    {
        _cfg = cfg;
        Text = "RemoteSwitch settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        Font = SystemFonts.MessageBoxFont;

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 430));

        void Row(string label, Control c)
        {
            c.Dock = DockStyle.Fill;
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 0) });
            grid.Controls.Add(c);
        }

        void Wide(Control c)
        {
            grid.Controls.Add(c);
            grid.SetColumnSpan(c, 2);
        }

        Row("Host Tailscale address", _host);
        Row("Agent port", _port);
        Row("Agent token", _token);
        Row("Moonlight host", _mlHost);
        Row("Moonlight.exe", _mlPath);
        Row("Moonlight apps (comma-separated)", _apps);
        Row("Default Moonlight app", _defaultApp);
        Row("Extra Moonlight options", _mlArgs);
        Row("Remote Desktop user (optional)", _rdpUser);
        Wide(_allMonitors);
        Wide(_clipboard);
        Wide(_rdpUseFile);
        Wide(_clipboardSync);
        Wide(_syncAny);
        Wide(_autoLock);
        Wide(_hotkeys);
        Row("Hotkey: Remote Desktop", _hkRdp);
        Row("Hotkey: Moonlight", _hkMoonlight);
        Row("Hotkey: Lock host PC", _hkLock);

        var test = new Button { Text = "Test connection", AutoSize = true };
        test.Click += async (_, _) => await TestAsync();
        var ok = new Button { Text = "Save", AutoSize = true, DialogResult = DialogResult.OK };
        ok.Click += (_, _) =>
        {
            // Refuse hotkeys that can't be understood, and keep the dialog open.
            var bad = new[] { _hkRdp, _hkMoonlight, _hkLock }
                .Where(t => t.Text.Trim().Length > 0 && !HotkeyWindow.TryParse(t.Text, out _, out _))
                .Select(t => t.Text.Trim()).ToList();
            if (bad.Count > 0)
            {
                _testResult.Text = $"Not a valid hotkey: {string.Join(", ", bad)}. Write it like Ctrl+Alt+R.";
                DialogResult = DialogResult.None;
                return;
            }
            SaveToConfig();
        };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, ok, test]);
        Wide(_testResult);
        Wide(buttons);

        Controls.Add(grid);
        AcceptButton = ok;
        CancelButton = cancel;

        _apps.TextChanged += (_, _) => RefreshDefaultApps(_defaultApp.SelectedItem as string);
        LoadFromConfig();
    }

    private void LoadFromConfig()
    {
        _host.Text = _cfg.HostAddress;
        _host.PlaceholderText = "e.g. 100.x.y.z (run 'tailscale ip -4' on the host PC)";
        _mlHost.PlaceholderText = "empty = same as the host address";
        _port.Value = _cfg.AgentPort;
        _token.PlaceholderText = _cfg.HasToken ? "(saved — leave empty to keep)" : "paste the token from install-agent.ps1";
        _mlHost.Text = _cfg.MoonlightHost;
        _mlPath.Text = _cfg.MoonlightPath;
        _apps.Text = string.Join(", ", _cfg.PlayApps);
        RefreshDefaultApps(_cfg.DefaultPlayApp);
        _mlArgs.Text = _cfg.MoonlightExtraArgs;
        _rdpUser.Text = _cfg.RdpUsername;
        _allMonitors.Checked = _cfg.RdpUseAllMonitors;
        _clipboard.Checked = _cfg.RdpRedirectClipboard;
        _rdpUseFile.Checked = _cfg.RdpUseFile;
        _clipboardSync.Checked = _cfg.ClipboardSync;
        _autoLock.Checked = _cfg.LockWhenMoonlightCloses;
        _hotkeys.Checked = _cfg.Hotkeys;
        _syncAny.Checked = _cfg.ClipboardSyncAnyMoonlight;
        _hkRdp.Text = _cfg.HotkeyRemoteDesktop;
        _hkMoonlight.Text = _cfg.HotkeyMoonlight;
        _hkLock.Text = _cfg.HotkeyLock;
    }

    private List<string> ParseApps() =>
        _apps.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    private void RefreshDefaultApps(string? keep)
    {
        var apps = ParseApps();
        _defaultApp.Items.Clear();
        foreach (var a in apps) _defaultApp.Items.Add(a);
        if (apps.Count == 0) return;
        _defaultApp.SelectedItem = keep is not null && apps.Contains(keep) ? keep : apps[0];
    }

    private void SaveToConfig()
    {
        _cfg.HostAddress = _host.Text.Trim();
        _cfg.AgentPort = (int)_port.Value;
        if (!string.IsNullOrWhiteSpace(_token.Text)) _cfg.SetToken(_token.Text);
        _cfg.MoonlightHost = _mlHost.Text.Trim();
        _cfg.MoonlightPath = _mlPath.Text.Trim();
        var apps = ParseApps();
        _cfg.PlayApps = apps.Count > 0 ? apps : ["Desktop"];
        _cfg.DefaultPlayApp = _defaultApp.SelectedItem as string ?? _cfg.PlayApps[0];
        _cfg.MoonlightExtraArgs = _mlArgs.Text.Trim();
        _cfg.RdpUsername = _rdpUser.Text.Trim();
        _cfg.RdpUseAllMonitors = _allMonitors.Checked;
        _cfg.RdpRedirectClipboard = _clipboard.Checked;
        _cfg.RdpUseFile = _rdpUseFile.Checked;
        _cfg.ClipboardSync = _clipboardSync.Checked;
        _cfg.LockWhenMoonlightCloses = _autoLock.Checked;
        _cfg.Hotkeys = _hotkeys.Checked;
        _cfg.ClipboardSyncAnyMoonlight = _syncAny.Checked;
        _cfg.HotkeyRemoteDesktop = _hkRdp.Text.Trim();
        _cfg.HotkeyMoonlight = _hkMoonlight.Text.Trim();
        _cfg.HotkeyLock = _hkLock.Text.Trim();
        _cfg.Save();
    }

    private async Task TestAsync()
    {
        // Test with what is typed now, without saving.
        var probe = ClientConfig.Load(_cfg.FilePath);
        probe.HostAddress = _host.Text.Trim();
        probe.AgentPort = (int)_port.Value;
        if (!string.IsNullOrWhiteSpace(_token.Text)) probe.SetToken(_token.Text);

        _testResult.Text = "Testing…";
        try
        {
            using var agent = new AgentClient(probe);
            _testResult.Text = "OK" + Environment.NewLine + Switcher.Describe(await agent.GetStatusAsync());
        }
        catch (SwitchException ex)
        {
            _testResult.Text = "Failed: " + ex.Message;
        }
    }
}
