using System.Runtime.InteropServices;

namespace RemoteSwitch.Client;

/// <summary>Hidden window that receives global hotkeys (RegisterHotKey).</summary>
public sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    private readonly Dictionary<int, Action> _actions = new();
    private int _nextId = 1;

    public HotkeyWindow() => CreateHandle(new CreateParams());

    /// <summary>
    /// Registers a hotkey written like "Ctrl+Alt+R" or "Ctrl+Shift+F9". Returns false if the text can't be
    /// understood or another app already owns the combination. An empty text registers nothing and returns true.
    /// </summary>
    public bool Register(string? hotkey, Action action)
    {
        if (string.IsNullOrWhiteSpace(hotkey)) return true;
        if (!TryParse(hotkey, out var modifiers, out var key)) return false;

        var id = _nextId++;
        if (!RegisterHotKey(Handle, id, modifiers | MOD_NOREPEAT, (uint)key)) return false;
        _actions[id] = action;
        return true;
    }

    /// <summary>Parses "Ctrl+Alt+R". At least one of Ctrl, Alt or Win is required, so plain typing is never taken.</summary>
    public static bool TryParse(string hotkey, out uint modifiers, out Keys key)
    {
        modifiers = 0;
        key = Keys.None;
        foreach (var part in hotkey.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= MOD_CONTROL; break;
                case "alt": modifiers |= MOD_ALT; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win" or "windows": modifiers |= MOD_WIN; break;
                default:
                    if (key != Keys.None) return false; // two keys
                    var name = part.Length == 1 && char.IsDigit(part[0]) ? "D" + part : part;
                    if (!Enum.TryParse(name, ignoreCase: true, out key) || key == Keys.None) return false;
                    break;
            }
        }
        return key != Keys.None && (modifiers & (MOD_CONTROL | MOD_ALT | MOD_WIN)) != 0;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && _actions.TryGetValue(m.WParam.ToInt32(), out var action))
        {
            action();
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(Handle, id);
        _actions.Clear();
        DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
