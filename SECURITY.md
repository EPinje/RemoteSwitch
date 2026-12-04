# Security

## Reporting a problem
Please report security problems privately, not in a public issue: use **Security → Report a vulnerability** on this repository (GitHub's private vulnerability reporting). Describe what you found and how to reproduce it. This is a hobby project maintained by one person, so allow some days for an answer.

Only the latest release gets fixes.

## What RemoteSwitch protects, and how
The agent on the host PC runs as SYSTEM, because moving a Windows session to the screen needs that. Everything else is built to keep that small:

- **Reachable only inside Tailscale.** The agent binds to the host PC's Tailscale address and refuses any peer outside `100.64.0.0/10`. The firewall rule from `install-agent.ps1` allows the same range, on the Tailscale adapter only. Traffic is plain HTTP inside Tailscale's encrypted WireGuard tunnel.
- **The tray app only sends through Tailscale.** It binds its connections to this PC's Tailscale address. With Tailscale off, it sends nothing, so the token can't reach another machine that happens to use the same address.
- **A secret token on every request.** 256 random bits, created at install, compared in constant time. Five wrong tokens within a minute lock that address out for five minutes. Requests without a token are refused but not counted, so they can't lock the real client out.
- **A few fixed actions.** Report session status, move a Remote Desktop session to the screen, lock the screen, read and write clipboard text, and keep or end the stream lease. No request can run a command or name a file.
- **One user.** The agent only moves sessions and shares the clipboard of the Windows user chosen at install (`-User`).
- **No password-free unlock of old sessions.** The agent only moves a *live* Remote Desktop session, or the one the tray app closed less than 15 seconds ago, to the screen. A session left disconnected needs a normal sign-in, unless the agent was installed with `-AllowReattach`.
- **Back to the screen only locked.** When Remote Desktop ends, the agent moves the session back to the host PC's own screen and locks it right away. Between the move and the lock the desktop is on that screen unlocked for a moment, normally under a second. If the lock can't be confirmed within a few seconds, the agent disconnects the session again, so the screen is never left open. `install-agent.ps1 -KeepDisconnected` turns the whole step off.
- **The host locks itself.** If the tray app's "still streaming" messages stop for 45 seconds, the agent locks the host PC.
- **Private clipboard content stays put.** Content marked with the Windows formats `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory = 0` or `CanUploadToCloudClipboard = 0`, as password managers do, is never synced.
- **The helper in your session gets only what it needs.** The agent starts it with your own (non-elevated) rights and passes it two pipe handles and nothing else.
- **Stored secrets.** On the host PC the token is in `%ProgramData%\RemoteSwitch\agent.json`, readable by SYSTEM and Administrators only. On the other PC it's encrypted with Windows DPAPI for your user.

## What it does not protect against
- **Anyone with the token and a device on your Tailscale network** can do everything the tray app can: lock the host PC, read and write its clipboard text, and move your live Remote Desktop session to the screen. Restrict who can reach the agent with a Tailscale access rule: [docs/tailscale-policy.md](docs/tailscale-policy.md).
- **Administrators of either PC** can read the token. On a PC managed by an employer or school, assume its administrators can.
- **Someone at the host PC while you stream** can see and use your desktop. That is how Moonlight works; the automatic locks limit it to the time you're streaming.
- **Streams from devices without RemoteSwitch** (a phone or tablet with Moonlight) are not locked automatically.
- **Clipboard sync moves text between the two PCs.** If one of them belongs to an employer or school, their rules may restrict that. Sync can be turned off in the tray menu.
- **The downloads are not code-signed.** From 0.4.0 on, releases are built by GitHub Actions from the tagged source and come with SHA-256 checksums, but Windows can't verify a publisher.
