using System.Diagnostics;

namespace RemoteSwitch.Client;

/// <summary>
/// Remembers which Moonlight processes RemoteSwitch started, and which ones it closed itself, in a small
/// file. The tray app and one-shot commands (RemoteSwitch.exe --moonlight) are separate processes, so they
/// share this through the file. A process is identified by its id plus start time, since Windows reuses ids.
/// </summary>
public static class StreamState
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(ClientConfig.Directory, "streams.state");

    /// <summary>"pid:startTicks" for a running process, or null if it has already exited.</summary>
    public static string? KeyOf(Process p)
    {
        try
        {
            return $"{p.Id}:{p.StartTime.ToUniversalTime().Ticks}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Keys of all Moonlight processes running now.</summary>
    public static HashSet<string> RunningMoonlight()
    {
        var keys = new HashSet<string>();
        foreach (var p in Process.GetProcessesByName("Moonlight"))
        {
            using (p)
            {
                if (KeyOf(p) is { } k) keys.Add(k);
            }
        }
        return keys;
    }

    public static void MarkStarted(Process p) => Append("started", KeyOf(p));
    public static void MarkSelfClosed(string? key) => Append("closed", key);

    /// <summary>RemoteSwitch started this Moonlight process (a stream, or "Open Moonlight").</summary>
    public static bool WasStartedByUs(string key) => Read().Contains("started " + key);

    /// <summary>RemoteSwitch closed this Moonlight process itself (switching, restarting, Lock).</summary>
    public static bool WasSelfClosed(string key) => Read().Contains("closed " + key);

    private static void Append(string kind, string? key)
    {
        if (key is null) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(ClientConfig.Directory);
                var lines = File.Exists(FilePath) ? File.ReadAllLines(FilePath).ToList() : new List<string>();
                lines.Add($"{kind} {key}");
                if (lines.Count > 60) lines = lines.Skip(lines.Count - 60).ToList(); // keep it small
                File.WriteAllLines(FilePath, lines);
            }
            catch (IOException)
            {
                // Another RemoteSwitch process is writing right now. Worst case: one extra or one missing lock.
            }
        }
    }

    private static HashSet<string> Read()
    {
        lock (Gate)
        {
            try
            {
                return File.Exists(FilePath) ? File.ReadAllLines(FilePath).ToHashSet() : new HashSet<string>();
            }
            catch (IOException)
            {
                return new HashSet<string>();
            }
        }
    }
}
