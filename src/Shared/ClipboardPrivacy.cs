using System.Runtime.InteropServices;

namespace RemoteSwitch.Shared;

/// <summary>
/// Tells whether the app that copied the clipboard content asked for it not to be recorded or sent
/// elsewhere. Password managers set these standard Windows clipboard formats, and Windows' own clipboard
/// history honours them. RemoteSwitch never syncs such content.
/// </summary>
public static class ClipboardPrivacy
{
    /// <summary>Checks the clipboard now. Returns false if the clipboard can't be opened.</summary>
    public static bool IsMarkedPrivateNow()
    {
        for (var i = 0; i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    return IsMarkedPrivate();
                }
                finally
                {
                    CloseClipboard();
                }
            }
            Thread.Sleep(30); // another app holds the clipboard for a moment
        }
        return false;
    }

    /// <summary>The same check, for a caller that already has the clipboard open.</summary>
    public static bool IsMarkedPrivate()
    {
        if (IsClipboardFormatAvailable(RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing")))
            return true;
        return IsZeroFlag("CanIncludeInClipboardHistory") || IsZeroFlag("CanUploadToCloudClipboard");
    }

    /// <summary>True when the named format is present and holds a DWORD of 0 ("no").</summary>
    private static bool IsZeroFlag(string formatName)
    {
        var format = RegisterClipboardFormat(formatName);
        if (format == 0 || !IsClipboardFormatAvailable(format)) return false;
        var h = GetClipboardData(format);
        if (h == IntPtr.Zero) return false;
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) return false;
        try
        {
            return GlobalSize(h).ToUInt64() >= 4 && Marshal.ReadInt32(p) == 0;
        }
        finally
        {
            GlobalUnlock(h);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint uFormat);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr hMem);
}
