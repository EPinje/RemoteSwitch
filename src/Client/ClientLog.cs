namespace RemoteSwitch.Client;

/// <summary>Small append-only log in %APPDATA%\RemoteSwitch\client.log (trimmed at 1 MB).</summary>
public static class ClientLog
{
    private static readonly object Gate = new();
    public static string PathName => System.IO.Path.Combine(ClientConfig.Directory, "client.log");

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(ClientConfig.Directory);
                var fi = new FileInfo(PathName);
                if (fi.Exists && fi.Length > 1_000_000) fi.Delete();
                File.AppendAllText(PathName, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch
            {
                // never fail on logging
            }
        }
    }
}
