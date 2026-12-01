using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Client;

/// <summary>Client settings, stored in %APPDATA%\RemoteSwitch\client.json. The token is DPAPI-protected.</summary>
public sealed class ClientConfig
{
    /// <summary>Home PC's Tailscale address (used for the agent and Remote Desktop).</summary>
    public string HostAddress { get; set; } = "";
    public int AgentPort { get; set; } = Protocol.DefaultPort;

    /// <summary>Host as Moonlight knows it: name, UUID or IP. The IP avoids trouble with "æ".</summary>
    public string MoonlightHost { get; set; } = "";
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

    public bool Hotkeys { get; set; } = true;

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

    /// <summary>Writes the .rdp file used for Work mode and returns its path.</summary>
    public string WriteRdpFile()
    {
        var path = Path.Combine(Path.GetDirectoryName(FilePath)!, "home.rdp");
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
