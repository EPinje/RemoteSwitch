using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Client;

/// <summary>
/// Syncs clipboard text both ways with the host PC while Moonlight is running.
/// This PC -> host: reacts to clipboard changes (AddClipboardFormatListener).
/// Host -> this PC: polls the host clipboard's sequence number every second.
/// Runs on the UI thread (timers + message window), so clipboard calls are on an STA thread.
/// </summary>
public sealed class ClipboardSync : NativeWindow, IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private readonly ClientConfig _cfg;
    private readonly Action<string, ToolTipIcon> _notify;
    private readonly System.Windows.Forms.Timer _watchMoonlight = new() { Interval = 2000 };
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 1000 };
    private readonly SemaphoreSlim _gate = new(1, 1);

    private AgentClient? _agent;
    private bool _active;
    private long _hostSeq = -1;
    private string? _lastText;   // last text sent or received; used to skip echoes
    private bool _warned;        // one pop-up per streaming session
    private string? _lastLogged; // avoid writing the same message to the log every second
    private bool _paused;        // host PC can't share its clipboard right now (nobody signed in on its screen)

    public ClipboardSync(ClientConfig cfg, Action<string, ToolTipIcon> notify)
    {
        _cfg = cfg;
        _notify = notify;
        CreateHandle(new CreateParams());
        AddClipboardFormatListener(Handle);

        _watchMoonlight.Tick += (_, _) => UpdateActive();
        _poll.Tick += async (_, _) => await PollHostAsync();
        _watchMoonlight.Start();
        UpdateActive();
    }

    public bool Active => _active;

    /// <summary>Call after settings change (token, address or the on/off switch).</summary>
    public void Reset()
    {
        _agent?.Dispose();
        _agent = null;
        UpdateActive();
    }

    /// <summary>Manual: send this PC's clipboard text to the host PC.</summary>
    public async Task<string> SendNowAsync()
    {
        var text = ReadLocal() ?? throw new SwitchException("The clipboard here has no text, or its content is marked private.");
        await PushAsync(text, force: true);
        return $"Sent {text.Length} characters to the host PC's clipboard.";
    }

    /// <summary>Manual: copy the host PC's clipboard text to this PC.</summary>
    public async Task<string> GetNowAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var dto = await Agent().GetClipboardAsync();
            _hostSeq = dto.Seq;
            if (string.IsNullOrEmpty(dto.Text)) throw new SwitchException("The host PC's clipboard has no text.");
            _lastText = dto.Text;
            WriteLocal(dto.Text);
            return $"Copied {dto.Text.Length} characters from the host PC.";
        }
        finally
        {
            _gate.Release();
        }
    }

    private void UpdateActive()
    {
        var want = _cfg.ClipboardSync && _cfg.HasToken && StreamRunning();
        if (want == _active) return;

        _active = want;
        if (want)
        {
            _hostSeq = -1;   // first poll only records the current state; nothing is overwritten at start
            _warned = false;
            _lastLogged = null;
            _paused = false;
            _poll.Start();
            Log("Clipboard sync on (streaming)");
        }
        else
        {
            _poll.Stop();
            Log("Clipboard sync off");
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE && _active)
        {
            var text = ReadLocal();
            if (text is not null) _ = PushSafeAsync(text);
        }
        base.WndProc(ref m);
    }

    private async Task PushSafeAsync(string text)
    {
        try
        {
            await PushAsync(text, force: false);
        }
        catch (HostUnavailableException ex)
        {
            Pause(ex.Message);
        }
        catch (SwitchException ex)
        {
            Warn(ex.Message);
        }
    }

    private async Task PushAsync(string text, bool force)
    {
        if (!force && text == _lastText) return; // echo of what we just received
        if (text.Length > Protocol.MaxClipboardChars)
            throw new SwitchException("Clipboard text is too large to send (max 1 million characters).");

        await _gate.WaitAsync();
        try
        {
            _lastText = text;
            _hostSeq = await Agent().SetClipboardAsync(text);
        }
        catch (SwitchException)
        {
            DropAgent();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PollHostAsync()
    {
        if (!_active || !await _gate.WaitAsync(0)) return; // skip a tick while another call runs
        try
        {
            var agent = Agent();
            var seq = await agent.ClipboardSeqAsync();
            if (_paused)
            {
                // Someone signed in again: start from the current state instead of pulling old text.
                _paused = false;
                _hostSeq = -1;
                Log("Clipboard sync resumed (signed in on the host PC)");
            }
            if (_hostSeq < 0 || seq == _hostSeq)
            {
                _hostSeq = seq;
                return;
            }

            var dto = await agent.GetClipboardAsync();
            _hostSeq = dto.Seq;
            if (string.IsNullOrEmpty(dto.Text) || dto.Text == _lastText) return;

            _lastText = dto.Text;
            WriteLocal(dto.Text); // triggers WM_CLIPBOARDUPDATE, which is skipped as an echo
        }
        catch (HostUnavailableException ex)
        {
            Pause(ex.Message);
        }
        catch (SwitchException ex)
        {
            DropAgent();
            Warn(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Expected state (e.g. host PC locked): pause quietly, no pop-up, logged once.</summary>
    private void Pause(string reason)
    {
        if (_paused) return;
        _paused = true;
        Log("Clipboard sync paused: " + reason);
    }

    private void Warn(string message)
    {
        Log("Clipboard sync: " + message);
        if (_warned) return;
        _warned = true;
        _notify("Clipboard sync: " + message, ToolTipIcon.Warning);
    }

    private void Log(string message)
    {
        if (message == _lastLogged) return;
        _lastLogged = message;
        ClientLog.Write(message);
    }

    private AgentClient Agent() => _agent ??= new AgentClient(_cfg);

    private void DropAgent()
    {
        _agent?.Dispose();
        _agent = null;
    }

    /// <summary>
    /// True while a Moonlight that RemoteSwitch started is running. With ClipboardSyncAnyMoonlight, any
    /// running Moonlight counts (also one started by hand, which may be streaming from a different PC).
    /// </summary>
    private bool StreamRunning()
    {
        var running = StreamState.RunningMoonlight();
        if (running.Count == 0) return false;
        return _cfg.ClipboardSyncAnyMoonlight || running.Any(StreamState.WasStartedByUs);
    }

    private static string? ReadLocal()
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (!Clipboard.ContainsText()) return null;
                if (ClipboardPrivacy.IsMarkedPrivateNow()) return null; // e.g. a password copied from a password manager
                return Clipboard.GetText();
            }
            catch (ExternalException)
            {
                Thread.Sleep(50); // another app holds the clipboard
            }
        }
        return null;
    }

    private static void WriteLocal(string text)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                Clipboard.SetText(text);
                return;
            }
            catch (ExternalException)
            {
                Thread.Sleep(50);
            }
        }
        throw new SwitchException("The clipboard here is busy; try again.");
    }

    public void Dispose()
    {
        _watchMoonlight.Dispose();
        _poll.Dispose();
        RemoveClipboardFormatListener(Handle);
        DropAgent();
        DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
