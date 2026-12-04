# RemoteSwitch

> Designed and built together by [@EPinje](https://github.com/EPinje) and Claude (Anthropic).

**[Download the latest release](https://github.com/EPinje/RemoteSwitch/releases/latest)** · [Changelog](CHANGELOG.md) · [Troubleshooting](docs/troubleshooting.md) · [Security](SECURITY.md)

RemoteSwitch is a small Windows tray app for working on another PC over Tailscale, the **host PC**. It switches between two ways of connecting, each with one hotkey:

- **Remote Desktop:** Windows Remote Desktop across all your monitors. Best for work.
- **Moonlight:** game streaming with Moonlight and Apollo. Best for games, video and 3D.

It also syncs clipboard text while you stream, and locks the host PC when you're done.

The host PC can be any Windows PC you have access to: a gaming PC at home, a workstation in the office, or a PC somewhere else. **This PC** is the one you sit at, running the tray app.

```
 this PC (tray app)                                  host PC
 ──────────────────                                  ───────
 Remote Desktop ─► mstsc /v: /multimon ────────────► Remote Desktop :3389
 Moonlight ──────► POST /to-console ─┐
 Lock ───────────► POST /lock ───────┼─ Tailscale ─► RemoteSwitch agent :47800 (SYSTEM)
 Clipboard ◄─────► /clipboard ───────┤                └─ helper in your session (clipboard, lock)
 "still streaming" ► /stream/keepalive ┘
 Moonlight ──────► Moonlight stream ───────────────► Apollo :47984-48010
```

**Why the agent is needed:** while you're connected with Remote Desktop, your Windows session belongs to that connection, and the host PC's own screen shows the lock screen. Moonlight streams the host PC's own screen, so it would show that lock screen. The agent moves your live Remote Desktop session back to the screen first, so Moonlight opens straight on your desktop. The agent also locks the host PC and gives access to its clipboard.

## Requirements
- Tailscale on both PCs, signed in to the same account.
- **Host PC:**
  - Windows Pro or higher, with Remote Desktop turned on (Settings → System → Remote Desktop)
  - Apollo installed as a service, with this PC paired in Moonlight and allowed to **Launch apps** in Apollo's client permissions
- **This PC:** Moonlight and the .NET 10 Desktop Runtime.

## Setup

### 1. Get the programs
Download both zips from the [latest release](https://github.com/EPinje/RemoteSwitch/releases/latest). From 0.4.0 on, releases are built by GitHub from the tagged source, and each has a `SHA256SUMS.txt` to check the downloads against. The programs aren't code-signed, so Windows SmartScreen may ask before running them.

Or build them yourself with the .NET 10 SDK:
```powershell
.\scripts\publish.ps1
```
That creates `publish\agent`, which is self-contained and needs no .NET on the host PC, and `publish\client`.

### 2. Host PC
Unzip the agent on the host PC. Then run this in an **administrator** PowerShell inside that folder:
```powershell
powershell -ExecutionPolicy Bypass -File .\install-agent.ps1
```
The script:
- installs the agent to `C:\Program Files\RemoteSwitch`
- creates a random token in `%ProgramData%\RemoteSwitch\agent.json` (readable by SYSTEM and Administrators only)
- limits the agent to **one Windows user**: the one signed in on the host PC's screen, or the one you name with `-User`
- registers a scheduled task that runs the agent as SYSTEM at startup
- adds a firewall rule that only allows Tailscale addresses on the Tailscale adapter
- checks that Remote Desktop is on
- prints the **token**

Options:

| Option | Meaning |
|---|---|
| `-ShowToken` | Only show the token again |
| `-NewToken` | Replace the token (enter the new one in the tray app's Settings) |
| `-User NAME` | The one user the agent serves, e.g. `PCNAME\name` or `name`. `-User ""` allows any user, which isn't advised on a PC with several accounts |
| `-AllowReattach` | See [Moonlight](#moonlight). Off by default |
| `-KeepDisconnected` | Don't move a session back to the host PC's screen when Remote Desktop ends. See [Moonlight](#moonlight) |

### 3. This PC
1. Run `RemoteSwitch.exe`. Settings opens the first time.
2. Enter the host PC's **Tailscale address** (run `tailscale ip -4` on the host PC, or see the Tailscale admin console → Machines).
3. Paste the token, click **Test connection**, then **Save**.
4. Set **Remote Desktop user** to your sign-in on the host PC, e.g. `MicrosoftAccount\you@example.com`.
5. To start RemoteSwitch with Windows, put a shortcut to it in `shell:startup`.

## Use

| Action | Default hotkey | What happens |
|---|---|---|
| **Remote Desktop** | Ctrl+Alt+R, or double-click the tray icon | Closes Moonlight and starts Remote Desktop directly on all monitors |
| **Moonlight** | Ctrl+Alt+M (default app), or tray → Moonlight → app | Brings your session back to the host PC's own screen if needed, closes Remote Desktop and starts Moonlight in the chosen app |
| **Lock host PC** | Ctrl+Alt+L | Closes Moonlight and locks the host PC's screen |
| Host status… | | Shows who is signed in on the host PC's screen, whether it's locked, whether Remote Desktop is active, whether Apollo runs, and the agent's version |

The hotkeys can be changed in Settings. **One-shot commands** (for shortcuts): `RemoteSwitch.exe --rdp`, `--moonlight "Virtual Display"`, `--lock` and `--status`.

### Remote Desktop
RemoteSwitch starts Remote Desktop with `mstsc /v:<address> /multimon`, not from a `.rdp` file, so Windows doesn't show its "Unknown publisher" security warning. Before connecting, it writes your clipboard and monitor choices into your own `Documents\Default.rdp` (keeping its other settings) and saves the Remote Desktop user as the suggested username. You then only enter your password.

### Moonlight
- **Right after a live Remote Desktop session:** RemoteSwitch tells the agent which session to expect, closes Remote Desktop on this PC, and the agent then moves that session to the host PC's own screen. Moonlight opens on your desktop without signing in. The agent accepts that just-closed session for 15 seconds only.
- **After you closed Remote Desktop yourself** (or the connection dropped), the agent moves your session back to the host PC's own screen and locks it at once. The host PC is then in the same state as after Start → Lock. Moonlight shows the lock screen, you sign in with your PIN or password, and the stream keeps running. This also works for Moonlight on a device without RemoteSwitch, such as a tablet.

  Why this matters: Windows by itself leaves the session disconnected. Signing in then swaps your session onto the screen, Apollo restarts for the new session, and the stream ends. With `-KeepDisconnected` the agent leaves it that way; RemoteSwitch then starts the stream again by itself, once, after you sign in. To let RemoteSwitch unlock such a disconnected session without a password, install the agent with `-AllowReattach`.
- **With Moonlight only** (no Remote Desktop before), RemoteSwitch just starts Moonlight.

Tip: turn on **Quit app on host PC after ending stream** in Moonlight's settings. Otherwise Apollo keeps the app, and with "Virtual Display" a virtual screen, running after you disconnect, which can leave the host PC's real monitor black.

### Locking
Lock uses the normal Windows lock, the same as **Start → account picture → Lock** on the host PC. Your session stays where it is, so when you sign in again through Moonlight, the stream continues. If the normal lock fails, the agent disconnects your session from the screen instead, which is just as safe.

The host PC is locked automatically in two ways:
- **When you quit Moonlight,** the tray app locks the host PC right away, and a short notice confirms it. It doesn't lock when RemoteSwitch closes Moonlight itself to switch to Remote Desktop or to restart the stream.
- **When the tray app goes away during a stream,** the host PC locks itself. While Moonlight runs, the tray app tells the agent "still streaming" every 10 seconds. If the agent hears nothing for 45 seconds (this PC went to sleep, lost its network, or the tray app was closed), it locks.

Both are on by default; **Lock the host PC when I quit Moonlight** in Settings turns both off.

Streams from other devices, such as a phone or tablet with Moonlight, are **not** locked automatically, since RemoteSwitch doesn't run there. Lock the host PC yourself when you stop.

### Clipboard sync
While a Moonlight stream that RemoteSwitch started is running, copied **text** syncs both ways within about a second. Only text is synced, up to 1 million characters.

- **Passwords stay put:** content that the copying app marks as private, as password managers do, is never synced, in either direction.
- While nobody is signed in on the host PC's screen, sync pauses quietly and continues once you're signed in.
- The tray menu's **Send clipboard to host** and **Get clipboard from host** work at any time.
- Inside Remote Desktop, Windows' own clipboard sharing is used instead.

## Settings
Settings are stored in `%APPDATA%\RemoteSwitch\client.json`. The token is encrypted with Windows DPAPI for your user.

| Setting | Default | Meaning |
|---|---|---|
| Host Tailscale address | empty: entered on first start | The host PC's Tailscale IP (`100.x.y.z`), used for the agent and Remote Desktop |
| Agent port | `47800` | Must match the agent |
| Agent token | | From `install-agent.ps1` |
| Moonlight host | empty | Host name, UUID or IP as Moonlight knows it. Empty means the host Tailscale address |
| Moonlight.exe | Program Files path | Where Moonlight is installed |
| Moonlight apps / default app | Desktop, Virtual Display, Steam Big Picture | Apps listed under Moonlight in the tray menu; the default is used by the Moonlight hotkey |
| Extra Moonlight options | `--no-absolute-mouse` | Any `Moonlight.exe stream` options (see `Moonlight.exe stream --help`) |
| Remote Desktop user | | E.g. `MicrosoftAccount\you@example.com`. RemoteSwitch never stores your Windows password |
| Use all my monitors | on | Remote Desktop on all monitors |
| Share clipboard | on | Windows' own clipboard sharing inside Remote Desktop |
| Open Remote Desktop from an .rdp file | off | The old way; shows Windows' publisher warning every time |
| Sync clipboard text while Moonlight is running | on | Text sync with the host PC during a stream |
| Also sync for a Moonlight I started myself | off | Counts any running Moonlight as a stream to the host PC, not only one started by RemoteSwitch |
| Lock the host PC when I quit Moonlight | on | The automatic lock, including the host PC locking itself when the tray app goes away |
| Use global hotkeys | on | Turns all three hotkeys on or off |
| Hotkey: Remote Desktop / Moonlight / Lock | Ctrl+Alt+R / M / L | Written like `Ctrl+Shift+F9`. Needs Ctrl, Alt or Win. Empty turns that one off. Restart RemoteSwitch to apply |

## Security
The short version: the agent only listens inside your Tailscale network, every request needs a secret token, and the agent can only do a few fixed things. Details, and how to report a problem, are in [SECURITY.md](SECURITY.md).

- **Network:** the agent binds only to the host PC's Tailscale address, and the firewall rule only allows Tailscale addresses. The tray app only sends through this PC's Tailscale adapter, so the token never leaves the encrypted tunnel.
- **Token:** 256 bits, checked on every request. Five wrong tokens within a minute lock that address out for five minutes.
- **Fixed actions:** report status, move the allowed user's Remote Desktop session to the screen, lock the screen, read and write clipboard text. The agent can't run arbitrary commands.
- **One user:** the agent only serves the Windows user chosen at install.
- **While you stream, anyone at the host PC can use your desktop.** The automatic locks above limit that to the time you're streaming.
- **Tighten it further** with a Tailscale access rule, so only this PC can reach the agent: [docs/tailscale-policy.md](docs/tailscale-policy.md).

## Logs
- This PC: `%APPDATA%\RemoteSwitch\client.log` (tray → **Open log**)
- Host PC: `%ProgramData%\RemoteSwitch\logs\agent-YYYYMMDD.log`

## Upgrading
- **Host PC:** download the new agent zip and rerun `install-agent.ps1` as administrator (with `-AllowReattach` again if you use it). It keeps the token and the allowed user, replaces the program and restarts the agent.
- **This PC:** replace `RemoteSwitch.exe`. Settings are kept.

**Host status…** shows both versions and says when they differ.

## Uninstall
- **Host PC** (as administrator): `.\uninstall-agent.ps1`. Add `-RemoveData` to also delete the token and logs.
- **This PC:** delete `RemoteSwitch.exe` and `%APPDATA%\RemoteSwitch`.

## Development

| Part | Runs on | What it does |
|---|---|---|
| `src/Client` → `RemoteSwitch.exe` | this PC | Tray app: Remote Desktop, Moonlight, Lock, clipboard sync, status and settings |
| `src/Agent` → `RemoteSwitch.Agent.exe` | host PC | Small HTTP service on the Tailscale address, port 47800. It runs as SYSTEM and starts a helper inside your session for the clipboard and the lock |
| `src/Shared` | both | Protocol types and shared helpers |
| `scripts/` | | `publish.ps1`, `check-scripts.ps1`, `install-agent.ps1`, `uninstall-agent.ps1` |
| `.github/workflows/` | | Build on every push; build and publish a release for every `v*` tag |

The version lives in `Directory.Build.props`. To release: update it and `CHANGELOG.md`, commit, then push a tag such as `v0.4.0`.

To test locally without touching any session:
```powershell
dotnet run --project src\Agent -- --dev
```
This binds 127.0.0.1:47800 and creates `agent.dev.json` with a token. It never moves or locks sessions (dry run) and uses this PC's own clipboard. Point a test `client.json` at `127.0.0.1`, set `$env:REMOTESWITCH_TOKEN` to the dev token, and run `RemoteSwitch.exe --config <test.json> --status`.

## License
MIT. See [LICENSE](LICENSE).
