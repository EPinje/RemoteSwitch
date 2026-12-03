namespace RemoteSwitch.Shared;

public static class UserNames
{
    /// <summary>
    /// True when <paramref name="user"/> ("PCNAME\name") is the allowed user. An allowed name with a
    /// backslash must match fully; a bare "name" matches that user name in any domain. Case is ignored.
    /// </summary>
    public static bool Matches(string? allowed, string? user)
    {
        allowed = (allowed ?? "").Trim();
        if (allowed.Length == 0 || string.IsNullOrEmpty(user)) return false;
        if (allowed.Contains('\\'))
            return string.Equals(user, allowed, StringComparison.OrdinalIgnoreCase);
        var name = user[(user.LastIndexOf('\\') + 1)..];
        return string.Equals(name, allowed, StringComparison.OrdinalIgnoreCase);
    }
}
