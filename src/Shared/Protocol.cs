using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteSwitch.Shared;

/// <summary>Wire protocol shared by the host agent and the tray client.</summary>
public static class Protocol
{
    /// <summary>Default agent port. Chosen to stay clear of Apollo/Sunshine (47984-48010, web UI 47990).</summary>
    public const int DefaultPort = 47800;

    public const string StatusPath = "/status";
    public const string ToConsolePath = "/to-console";
    public const string PrepareToConsolePath = "/to-console/prepare";
    public const string LockPath = "/lock";
    public const string ClipboardPath = "/clipboard";
    public const string ClipboardSeqPath = "/clipboard/seq";
    public const string StreamKeepAlivePath = "/stream/keepalive";
    public const string StreamEndPath = "/stream/end";

    /// <summary>
    /// While a stream runs, the tray app tells the agent "still streaming" every <see cref="KeepAliveSeconds"/>.
    /// If the agent hears nothing for <see cref="LeaseSeconds"/>, it locks the host PC by itself.
    /// </summary>
    public const int KeepAliveSeconds = 10;
    public const int LeaseSeconds = 45;

    /// <summary>Version of this build (from Directory.Build.props), e.g. "0.4.0".</summary>
    public static string Version =>
        typeof(Protocol).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    /// <summary>Largest clipboard text accepted, in characters.</summary>
    public const int MaxClipboardChars = 1_000_000;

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

/// <summary>One Windows session on the host PC.</summary>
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
    bool DryRun,
    bool ConsoleLocked = false,
    string? AgentVersion = null,
    string? AllowedUser = null,
    bool StreamLeaseActive = false);

/// <summary>Answer to POST /stream/keepalive and /stream/end.</summary>
public sealed record LeaseDto(bool Active, int Seconds);

/// <summary>Answer to POST /to-console. NeedsSignIn: a disconnected session exists but is not reattached by policy.</summary>
public sealed record ToConsoleResultDto(bool Moved, bool AlreadyOnConsole, string Reason, bool NeedsSignIn = false);

/// <summary>
/// Answer to POST /to-console/prepare. RdpSessionId is the live Remote Desktop session the agent will
/// accept for the next /to-console within 15 s, even after the client has closed its Remote Desktop window.
/// </summary>
public sealed record PrepareResultDto(int? RdpSessionId, string Reason);

/// <summary>Answer to POST /lock.</summary>
public sealed record LockResultDto(bool Locked, string Reason);

/// <summary>Clipboard text with the host PC's clipboard sequence number. Text is null when not text or empty.</summary>
public sealed record ClipboardDto(long Seq, string? Text);

/// <summary>Body of PUT /clipboard.</summary>
public sealed record ClipboardSetDto(string Text);
