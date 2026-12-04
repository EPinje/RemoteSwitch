using System.Text.Json;
using RemoteSwitch.Shared;

namespace RemoteSwitch.Agent;

/// <summary>Agent settings, stored in %ProgramData%\RemoteSwitch\agent.json (written by install-agent.ps1).</summary>
public sealed class AgentConfig
{
    public string Token { get; set; } = "";
    public int Port { get; set; } = Protocol.DefaultPort;

    /// <summary>
    /// When true, starting Moonlight may also bring a *disconnected* session back to the console without a password.
    /// Off by default: then only a live Remote Desktop session is taken over, and a disconnected
    /// session needs a normal sign-in on the lock screen.
    /// </summary>
    public bool AllowReattachDisconnected { get; set; }

    /// <summary>
    /// The only Windows user whose sessions the agent moves to the screen and whose clipboard it shares,
    /// e.g. "PCNAME\name" or just "name". Set by install-agent.ps1. Empty means any user (not advised on a
    /// PC with several accounts).
    /// </summary>
    public string AllowedUser { get; set; } = "";

    /// <summary>
    /// When true (the default), a session that Remote Desktop leaves disconnected is moved back to the host
    /// PC's own screen and locked at once, so the PC is in its normal locked state. Signing in through
    /// Moonlight is then a plain unlock and the stream survives. install-agent.ps1 -KeepDisconnected turns it off.
    /// </summary>
    public bool ReturnToScreenLocked { get; set; } = true;

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteSwitch");

    public static AgentConfig Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Config not found: {path}. Run install-agent.ps1 first.", path);

        var cfg = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), Protocol.Json)
                  ?? throw new InvalidDataException($"Config is empty: {path}");

        if (string.IsNullOrWhiteSpace(cfg.Token) || cfg.Token.Length < 32)
            throw new InvalidDataException($"Config has no valid token: {path}");

        return cfg;
    }

    /// <summary>Dev mode only: load or create a config next to the working directory.</summary>
    public static AgentConfig LoadOrCreateDev(string path, out bool created)
    {
        created = false;
        if (File.Exists(path)) return Load(path);

        var cfg = new AgentConfig { Token = Protocol.NewToken() };
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, Protocol.Json));
        created = true;
        return cfg;
    }
}
