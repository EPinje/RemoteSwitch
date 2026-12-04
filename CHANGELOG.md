# Changelog

## 0.5.0
- **After Remote Desktop, the host PC goes back to its normal locked state.** When you close Remote Desktop yourself, or the connection drops, the agent moves your session back to the host PC's own screen and locks it at once. Signing in through Moonlight is then a plain unlock, so the stream no longer ends when you sign in. It works from any device, also one without RemoteSwitch. `install-agent.ps1 -KeepDisconnected` keeps the old behaviour.
- The switch from Remote Desktop to Moonlight with RemoteSwitch is unchanged: it still opens on your desktop without signing in.
- The tray app says "Sign in on the lock screen" when it starts Moonlight on a locked host PC.

Only the agent needs this update for the new behaviour: rerun `install-agent.ps1` as administrator on the host PC.

## 0.4.1
- **Fixed: the installer could save a user name that doesn't exist.** On some PCs Windows reports the signed-in user as `Name\PCNAME\user`. The agent then served nobody: switching to Moonlight left Remote Desktop open, and clipboard sync stayed paused. `install-agent.ps1` now checks every name against Windows, and replaces a wrong saved name when you run it again.
- When a Remote Desktop session belongs to a user the agent doesn't serve, the switch to Moonlight stops with a message that says so.
- **Host status…** shows when the allowed user and the signed-in user differ.

If you installed 0.4.0, rerun `install-agent.ps1` from this release as administrator on the host PC.

## 0.4.0
Safety:
- **The host PC locks itself** when the tray app's "still streaming" messages stop for 45 seconds (the other PC went to sleep, lost its network, or the tray app was closed).
- **Quitting Moonlight always locks**, also right after a switch. RemoteSwitch now tracks exactly which Moonlight processes it closed itself, instead of skipping the lock for 20 seconds after any switch.
- **Passwords are not synced:** clipboard content that the copying app marks as private, as password managers do, stays on the PC it was copied on.
- **The tray app only sends through Tailscale,** so the token can't leave the encrypted tunnel when Tailscale is off.
- **One user:** the agent only serves the Windows user chosen at install (`install-agent.ps1 -User`), by default the one signed in on the host PC's screen.
- Requests without a token no longer count toward the lockout, so a web page can't lock the tray app out.
- The helper in your session is started with only the two handles it needs, and the scheduled task's program path is quoted.

Improvements:
- **Version numbers:** both programs know their version. **Host status…** shows both and says when they differ.
- **Hotkeys can be changed** in Settings.
- **Clipboard sync only runs for a stream RemoteSwitch started** (a setting brings back the old behaviour).
- `RemoteSwitch.exe --moonlight` from a shortcut no longer makes a running tray app lock the host PC.
- Releases are built by GitHub Actions from the tagged source, with SHA-256 checksums. All PowerShell scripts are syntax-checked before every build.
- Docs: shorter README, `docs/troubleshooting.md`, `docs/tailscale-policy.md`, `SECURITY.md` and this changelog.

Upgrade both parts: the agent on the host PC (rerun `install-agent.ps1` as administrator; the token is kept) and `RemoteSwitch.exe` on this PC.

## 0.3.3
- The host PC locks right away when you quit Moonlight, even if you start it again a moment later.

## 0.3.2
- Quiet handover from Remote Desktop to Moonlight: Remote Desktop is closed first, so its "another connection was made" notice no longer flashes.
- Fixed `install-agent.ps1`, which could not be parsed in 0.3.0–0.3.2 as first published.

## 0.3.1
- Lock uses the normal Windows lock, so a Moonlight stream survives signing in again.
- Host status shows whether the host PC is locked.

## 0.3.0
- "Host PC" wording, and Remote Desktop / Moonlight instead of Work / Play, with hotkeys Ctrl+Alt+R and Ctrl+Alt+M.
- Reconnects once when the host ends the stream right after you sign in.
- No built-in default address: the host PC's Tailscale address is entered on first start.

## 0.2.1
- Locks the host PC automatically when you quit Moonlight.
- Clipboard sync pauses quietly while nobody is signed in on the host PC's screen.

## 0.2.0
- Remote Desktop starts directly, without Windows' "Unknown publisher" warning.
- Clipboard text sync while Moonlight is running.
- A session left disconnected is no longer unlocked without a password (`-AllowReattach` brings that back).
- Lock host PC.

## 0.1.0
- First version: a tray app with Work (Remote Desktop) and Play (Moonlight) modes, and an agent that moves the session to the host PC's screen.
