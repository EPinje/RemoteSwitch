using System.Runtime.InteropServices;

namespace RemoteSwitch.Agent;

/// <summary>Win32 clipboard access for Unicode text. Must run inside the user's session.</summary>
public static class NativeClipboard
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    public static long Sequence() => GetClipboardSequenceNumber();

    /// <summary>Returns the clipboard text, or null if the clipboard holds no text.</summary>
    public static string? GetText()
    {
        Open();
        try
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
            if (RemoteSwitch.Shared.ClipboardPrivacy.IsMarkedPrivate()) return null; // e.g. a password copied from a password manager
            var h = GetClipboardData(CF_UNICODETEXT);
            if (h == IntPtr.Zero) return null;
            var p = GlobalLock(h);
            if (p == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(p);
            }
            finally
            {
                GlobalUnlock(h);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static void SetText(string text)
    {
        var bytes = (text.Length + 1) * 2;
        var h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
        if (h == IntPtr.Zero) throw new OutOfMemoryException("GlobalAlloc failed");

        var p = GlobalLock(h);
        try
        {
            var chars = text.ToCharArray();
            Marshal.Copy(chars, 0, p, chars.Length);
            Marshal.WriteInt16(p, chars.Length * 2, 0);
        }
        finally
        {
            GlobalUnlock(h);
        }

        Open();
        try
        {
            EmptyClipboard();
            if (SetClipboardData(CF_UNICODETEXT, h) == IntPtr.Zero)
            {
                GlobalFree(h);
                throw new InvalidOperationException($"SetClipboardData failed ({Marshal.GetLastWin32Error()})");
            }
            // On success the system owns the memory.
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Another app may hold the clipboard briefly; retry for up to ~1 s.</summary>
    private static void Open()
    {
        for (var i = 0; i < 20; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return;
            Thread.Sleep(50);
        }
        throw new InvalidOperationException("Clipboard is busy");
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr hMem);
}
