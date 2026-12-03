using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Client;

/// <summary>Client settings, stored in %APPDATA%\RemoteSwitch\client.json. The token is DPAPI-protected.</summary>
public sealed class ClientConfig
{
    /// <summary>Host PC's Tailscale address (used for the agent and Remote Desktop). Entered in Settings on first start.</summary>
    public string HostAddress { get; set; } = "";
    public int AgentPort { get; set; } = Protocol.DefaultPort;

    /// <summary>
    /// Host as Moonlight knows it: name, UUID or IP. Empty means the same as HostAddress
    /// (an IP also avoids trouble with non-ASCII PC names).
    /// </summary>
    public string MoonlightHost { get; set; } = "";

    [JsonIgnore]
    public string EffectiveMoonlightHost =>
        string.IsNullOrWhiteSpace(MoonlightHost) ? HostAddress.Trim() : MoonlightHost.Trim();

    [JsonIgnore]
    public bool HasHost => !string.IsNullOrWhiteSpace(HostAddress);

    /// <summary>Throws a readable error when the host address hasn't been entered yet.</summary>
    public void RequireHost()
    {
        if (!HasHost)
            throw new SwitchException("Enter the host PC's Tailscale address in Settings first.");
    }
    public string MoonlightPath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Moonlight Game Streaming", "Moonlight.exe");
    public List<string> PlayApps { get; set; } = ["Desktop", "Virtual Display", "Steam Big Picture"];
    public string DefaultPlayApp { get; set; } = "Desktop";
    /// <summary>Extra Moonlight 'stream' options, e.g. "--no-absolute-mouse --performance-overlay".</summary>
    public string MoonlightExtraArgs { get; set; } = "--no-absolute-mouse";

    public bool RdpUseAllMonitors { get; set; } = true;
    public bool RdpRedirectClipboard { get; set; } = true;
    /// <summary>Optional Windows user name for Remote Desktop (never the password).</summary>
    public string RdpUsername { get; set; } = "";

    /// <summary>
    /// Opens Remote Desktop from a generated .rdp file instead of "mstsc /v:". Off by default: Windows shows an
    /// "Unknown publisher" warning every time an unsigned .rdp file is opened.
    /// </summary>
    public bool RdpUseFile { get; set; }

    /// <summary>Sync clipboard text both ways while Moonlight is running.</summary>
    public bool ClipboardSync { get; set; } = true;

    /// <summary>Lock the host PC when you quit Moonlight (not when RemoteSwitch closes it to switch).</summary>
    public bool LockWhenMoonlightCloses { get; set; } = true;

    /// <summary>
    /// Off (default): clipboard sync only runs for Moonlight started by RemoteSwitch. On: any running Moonlight
    /// counts as a stream to the host PC, also one you started yourself or that streams from another PC.
    /// </summary>
    public bool ClipboardSyncAnyMoonlight { get; set; }

    public bool Hotkeys { get; set; } = true;

    /// <summary>Global hotkeys, written like "Ctrl+Alt+R". Empty turns that one off.</summary>
    public string HotkeyRemoteDesktop { get; set; } = "Ctrl+Alt+R";
    public string HotkeyMoonlight { get; set; } = "Ctrl+Alt+M";
    public string HotkeyLock { get; set; } = "Ctrl+Alt+L";

    /// <summary>DPAPI (CurrentUser) protected agent token, base64.</summary>
    public string ProtectedToken { get; set; } = "";

    [JsonIgnore] public string FilePath { get; private set; } = DefaultPath;

    public static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteSwitch");

    public static string DefaultPath => Path.Combine(Directory, "client.json");

    public static ClientConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        ClientConfig cfg;
        if (File.Exists(path))
        {
            cfg = JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(path), Protocol.Json) ?? new ClientConfig();
        }
        else
        {
            cfg = new ClientConfig();
        }
        cfg.FilePath = path;
        if (cfg.PlayApps.Count == 0) cfg.PlayApps.Add("Desktop");
        return cfg;
    }

    public void Save()
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Protocol.Json));
    }

    /// <summary>The agent token. REMOTESWITCH_TOKEN overrides the stored one (handy for testing).</summary>
    public string? GetToken()
    {
        var env = Environment.GetEnvironmentVariable("REMOTESWITCH_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        if (string.IsNullOrEmpty(ProtectedToken)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedToken), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (CryptographicException)
        {
            return null; // e.g. config copied from another user/PC
        }
    }

    public void SetToken(string token)
    {
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(token.Trim()), Entropy, DataProtectionScope.CurrentUser);
        ProtectedToken = Convert.ToBase64String(bytes);
    }

    public bool HasToken => GetToken() is not null;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RemoteSwitch.v1");

    /// <summary>
    /// Prepares a direct "mstsc /v:" launch: puts the clipboard and monitor choices into the user's own
    /// Documents\Default.rdp (which mstsc reads for /v: connections) and the Remote Desktop username
    /// into mstsc's per-server username hint. Other lines of Default.rdp are kept as they are.
    /// </summary>
    public void PrepareDirectLaunch()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Default.rdp");
        var wanted = new Dictionary<string, string>
        {
            ["redirectclipboard:i:"] = RdpRedirectClipboard ? "1" : "0",
            ["use multimon:i:"] = RdpUseAllMonitors ? "1" : "0",
        };
        if (RdpUseAllMonitors) wanted["screen mode id:i:"] = "2";

        var lines = File.Exists(path)
            ? File.ReadAllLines(path).Where(l => l.Length > 0).ToList() // detects the UTF-16 BOM
            : new List<string>();

        foreach (var (key, value) in wanted)
        {
            var i = lines.FindIndex(l => l.StartsWith(key, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) lines[i] = key + value;
            else lines.Add(key + value);
        }

        try
        {
            var attrs = File.Exists(path) ? File.GetAttributes(path) : FileAttributes.Normal;
            if (attrs.HasFlag(FileAttributes.Hidden)) File.SetAttributes(path, attrs & ~FileAttributes.Hidden);
            File.WriteAllLines(path, lines, Encoding.Unicode);
            File.SetAttributes(path, attrs.HasFlag(FileAttributes.Hidden) ? attrs : FileAttributes.Hidden | FileAttributes.Archive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ClientLog.Write($"Could not update {path}: {ex.Message}");
        }

        if (!string.IsNullOrWhiteSpace(RdpUsername))
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                $@"Software\Microsoft\Terminal Server Client\Servers\{HostAddress}");
            if (!string.Equals(key.GetValue("UsernameHint") as string, RdpUsername.Trim(), StringComparison.OrdinalIgnoreCase))
                key.SetValue("UsernameHint", RdpUsername.Trim());
        }
    }

    /// <summary>Writes the .rdp file used for Remote Desktop when RdpUseFile is on, and returns its path.</summary>
    public string WriteRdpFile()
    {
        var path = Path.Combine(Path.GetDirectoryName(FilePath)!, "host.rdp");
        var sb = new StringBuilder();
        sb.AppendLine($"full address:s:{HostAddress}");
        sb.AppendLine($"use multimon:i:{(RdpUseAllMonitors ? 1 : 0)}");
        sb.AppendLine("screen mode id:i:2");
        sb.AppendLine($"redirectclipboard:i:{(RdpRedirectClipboard ? 1 : 0)}");
        sb.AppendLine("audiomode:i:0");
        sb.AppendLine("prompt for credentials:i:0");
        sb.AppendLine("authentication level:i:2");
        sb.AppendLine("autoreconnection enabled:i:1");
        sb.AppendLine("smart sizing:i:1");
        if (!string.IsNullOrWhiteSpace(RdpUsername)) sb.AppendLine($"username:s:{RdpUsername.Trim()}");

        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, sb.ToString(), Encoding.Unicode); // mstsc's native .rdp encoding
        return path;
    }
}
