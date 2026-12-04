using RemoteSwitch.Shared;

namespace RemoteSwitch.Agent;

/// <summary>
/// Decides when a session that Remote Desktop left behind should go back to the host PC's own screen.
/// It only follows sessions it has itself seen live on Remote Desktop, for the allowed user, and waits
/// a short moment so a quiet switch to Moonlight (which reattaches the session unlocked) or a quick
/// reconnect goes first. Pure logic: no Windows calls, so it can be tested with made-up sessions.
/// </summary>
public sealed class ReturnWatch
{
    /// <summary>How long a session must have been disconnected before it is returned.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    private readonly Dictionary<int, (string User, DateTime? Since)> _seen = new();

    /// <summary>
    /// Call about once a second with the current sessions. Returns the session to move back to the
    /// screen (and lock) now, or null. A session is returned at most once per disconnect.
    /// </summary>
    /// <param name="preparedId">A session the tray app is about to take over itself; left alone meanwhile.</param>
    public SessionInfo? Step(IReadOnlyList<SessionInfo> sessions, int consoleId, Func<string?, bool> allowed,
        int? preparedId, DateTime now)
    {
        var console = sessions.FirstOrDefault(s => s.Id == consoleId);
        var consoleHasUser = console is { State: "Active" } && !string.IsNullOrEmpty(console.User);

        foreach (var s in sessions)
        {
            if (s.State == "Active" && IsRdp(s) && !string.IsNullOrEmpty(s.User) && allowed(s.User))
                _seen[s.Id] = (s.User, null);
        }

        foreach (var id in _seen.Keys.ToList())
        {
            var (user, since) = _seen[id];
            var s = sessions.FirstOrDefault(x => x.Id == id);

            // Signed out, or the id now belongs to someone else: nothing to return.
            if (s is null || !string.Equals(s.User, user, StringComparison.OrdinalIgnoreCase))
            {
                _seen.Remove(id);
                continue;
            }

            if (s.State == "Active")
            {
                if (!IsRdp(s)) _seen.Remove(id); // it is on the screen already (moved, or signed in there)
                continue;
            }

            if (s.State != "Disconnected") continue; // in between states: look again next time

            if (consoleHasUser)
            {
                _seen.Remove(id); // someone is using the screen: never push them aside
                continue;
            }

            if (preparedId == id)
            {
                _seen[id] = (user, null); // the tray app takes it from here; start counting afterwards
                continue;
            }

            since ??= now;
            if (now - since.Value >= Grace)
            {
                _seen.Remove(id);
                return s;
            }
            _seen[id] = (user, since);
        }

        return null;
    }

    private static bool IsRdp(SessionInfo s) => s.Station.StartsWith("RDP-Tcp#", StringComparison.OrdinalIgnoreCase);
}
