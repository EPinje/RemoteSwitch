namespace RemoteSwitch.Agent;

/// <summary>Tiny daily-rolling text log. Keeps the last 14 days.</summary>
public sealed class FileLog
{
    private readonly string _dir;
    private readonly object _gate = new();

    public FileLog(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(_dir);
        Prune();
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var now = DateTime.Now;
        var line = $"{now:yyyy-MM-dd HH:mm:ss} {level,-5} {message}";
        lock (_gate)
        {
            Console.WriteLine(line);
            try
            {
                File.AppendAllText(Path.Combine(_dir, $"agent-{now:yyyyMMdd}.log"), line + Environment.NewLine);
            }
            catch
            {
                // Logging must never take the agent down.
            }
        }
    }

    private void Prune()
    {
        try
        {
            foreach (var f in Directory.GetFiles(_dir, "agent-*.log"))
            {
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-14)) File.Delete(f);
            }
        }
        catch
        {
            // ignore
        }
    }
}
