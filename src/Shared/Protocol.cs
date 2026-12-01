using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteSwitch.Shared;

/// <summary>Wire protocol shared by the home agent and the tray client.</summary>
public static class Protocol
{
    /// <summary>Default agent port. Chosen to stay clear of Apollo/Sunshine (47984-48010, web UI 47990).</summary>
    public const int DefaultPort = 47800;

    public const string StatusPath = "/status";
    public const string ToConsolePath = "/to-console";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>Creates a new random token (32 bytes, base64url, no padding).</summary>
    public static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Constant-time comparison of two tokens.</summary>
    public static bool TokensEqual(string? a, string? b)
    {
        if (a is null || b is null) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }
}

/// <summary>One Windows session on the home PC.</summary>
public sealed record SessionInfo(int Id, string Station, string State, string? User);

/// <summary>Answer to GET /status.</summary>
public sealed record StatusDto(
    string Machine,
    int ConsoleSessionId,
    string? ConsoleUser,
    bool ConsoleHasUser,
    bool RdpActive,
    int? RdpSessionId,
    string? RdpUser,
    bool StreamHostRunning,
    IReadOnlyList<SessionInfo> Sessions,
    bool DryRun);

/// <summary>Answer to POST /to-console.</summary>
public sealed record ToConsoleResultDto(bool Moved, bool AlreadyOnConsole, string Reason);
