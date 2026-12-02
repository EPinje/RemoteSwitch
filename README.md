# RemoteSwitch

> Designed and built together by [@EPinje](https://github.com/EPinje) and Claude (Anthropic).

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
 Clipboard ◄─────► /clipboard ───────┘                └─ clipboard companion (in your session)
 Moonlight ──────► Moonlight stream ───────────────► Apollo :47984-48010
```

**Why the agent is needed:** while you're connected with Remote Desktop, your Windows session belongs to that connection, and the host PC's own screen shows the lock screen. Moonlight streams the host PC's own screen, so it would show that lock screen. The agent moves your live Remote Desktop session back to the screen first, so Moonlight opens straight on your desktop. The agent also provides the lock action and clipboard access, both described below.

## Parts

| Part | Runs on | What it does |
|---|---|---|
| `src/Client` → `RemoteSwitch.exe` | this PC | Tray app: Remote Desktop, Moonlight, Lock, clipboard sync, status and settings |
| `src/Agent` → `RemoteSwitch.Agent.exe` | host PC | Small HTTP service on the Tailscale address, port 47800. It runs as SYSTEM and starts a clipboard companion inside your session when needed |
| `src/Shared` | both | Protocol types |
| `scripts/` | | `publish.ps1`, `install-agent.ps1`, `uninstall-agent.ps1` |

## Requirements
- Tailscale on both PCs, signed in to the same account.
- **Host PC:**
  - Windows Pro or higher, with Remote Desktop turned on (Settings → System → Remote Desktop)
  - Apollo installed as a service, with this PC paired in Moonlight and allowed to **Launch apps** in Apollo's client permissions
- **This PC:** Moonlight and the .NET 10 Desktop Runtime.

## Setup

### 1. Get the programs
Either download both zips from the latest GitHub release, or build them yourself:
```powershell
.\scripts\publish.ps1
```
That creates `publish\agent`, which is self-contained and needs no .NET on the host PC, and `publish\client`.

### 2. Host PC
Copy the agent folder to the host PC. Then run this in an **administrator** PowerShell inside that folder:
```powershell
powershell -ExecutionPolicy Bypass -File .\install-agent.ps1
```
The script:
- installs the agent to `C:\Program Files\RemoteSwitch`
- creates a random token in `%ProgramData%\RemoteSwitch\agent.json` (readable by SYSTEM and Administrators only)
- registers a scheduled task that runs the agent as SYSTEM at startup
- adds a firewall rule that only allows Tailscale addresses on the Tailscale adapter
- checks that Remote Desktop is on
- prints the **token**

Show the token again later with `.\install-agent.ps1 -ShowToken`.

**Optional, `-AllowReattach`:** see [Moonlight](#moonlight) for what this changes. It's off by default.

### 3. This PC
1. Run `RemoteSwitch.exe`. Settings opens the first time.
2. Enter the host PC's **Tailscale address** (run `tailscale ip -4` on the host PC, or see the Tailscale admin console → Machines).
3. Paste the token, click **Test connection**, then **Save**.
4. Set **Remote Desktop user** to your sign-in on the host PC, e.g. `MicrosoftAccount\you@example.com`.
5. To start RemoteSwitch with Windows, put a shortcut to it in `shell:startup`.

## Use

| Action | Hotkey | What happens |
|---|---|---|
| **Remote Desktop** | Ctrl+Alt+R, or double-click the tray icon | Closes Moonlight and starts Remote Desktop directly on all monitors |
| **Moonlight** | Ctrl+Alt+M (default app), or tray → Moonlight → app | Brings your session back to the host PC's own screen if needed, closes Remote Desktop and starts Moonlight in the chosen app |
| **Lock host PC** | Ctrl+Alt+L | Closes Moonlight and locks the host PC's screen |
| Host status… | | Shows who is signed in on the host PC's screen, whether Remote Desktop is active, and whether Apollo runs |

**One-shot commands** (for shortcuts): `RemoteSwitch.exe --rdp`, `--moonlight "Virtual Display"`, `--lock` and `--status`. The older names `--work` and `--play` still work.

### Remote Desktop
RemoteSwitch starts Remote Desktop with `mstsc /v:<address> /multimon`, not from a `.rdp` file, so Windows doesn't show its "Unknown publisher" security warning. Windows shows that warning every time an unsigned `.rdp` file is opened, and resets the clipboard checkbox each time.

Before connecting, RemoteSwitch:
- writes your clipboard and monitor choices into your own `Documents\Default.rdp`, keeping its other settings
- saves the Remote Desktop user as Remote Desktop's suggested username for that address

You then only enter your password.

### Moonlight
- **Right after a live Remote Desktop session:** RemoteSwitch moves that session to the host PC's own screen, so Moonlight opens on your desktop without signing in. It first tells the agent which session to expect, then closes Remote Desktop on this PC, and only then moves the session. That way Remote Desktop doesn't flash "You have been disconnected because another connection was made". The agent accepts that just-closed session for 15 seconds only.
- **After a session that was left disconnected** (you closed Remote Desktop without signing out), RemoteSwitch does **not** unlock it by default. Moonlight shows the lock screen, and you sign in with your PIN or password, as at the PC. This stops a session from hours ago from suddenly appearing unlocked on the host PC's screen.

  To let RemoteSwitch unlock such a session too, install the agent with `-AllowReattach`.
- **With Moonlight only** (no Remote Desktop before), RemoteSwitch just starts Moonlight.

**Reconnect after signing in:** after a session was left *disconnected* (you closed Remote Desktop without signing out), the host PC's screen shows a separate sign-in screen. When you sign in there through Moonlight, Windows swaps your session onto the screen, and Apollo ends the stream. If that happens within 45 seconds of signing in, RemoteSwitch starts the stream again by itself (once), and you land on your desktop. After a normal lock (see below), the stream simply continues when you sign in.

### Lock host PC
Lock uses the normal Windows lock, the same as **Start → account picture → Lock** on the host PC. Your session stays where it is, the screen shows the lock screen, and getting back in needs your password or PIN, either at the PC or through Moonlight. When you sign in through Moonlight, the stream continues.

The agent runs as a background service, so it asks the small helper in your session to do the lock. If that fails, the agent locks by disconnecting your session from the screen instead. That's just as safe, but Apollo then ends the stream when you sign in, and RemoteSwitch reconnects (see above).

**Automatic lock:** when you quit Moonlight yourself, RemoteSwitch locks the host PC right away, and a short notice confirms it. That also applies if you start Moonlight again a moment later: you then sign in once on the lock screen, and the stream continues. This is on by default; turn it off with **Lock the host PC when I quit Moonlight** in Settings. RemoteSwitch doesn't lock:
- when it closes Moonlight itself to switch to Remote Desktop, or to restart Moonlight
- when it reconnects after you signed in (see above)

Ctrl+Alt+L locks at any time.

### Clipboard sync
While Moonlight is running and **Clipboard sync while streaming** is checked in the tray menu (on by default), copied **text** syncs both ways within about a second:
- This PC → host PC: sent as soon as you copy.
- Host PC → this PC: the host PC's clipboard is checked every second.

Only text is synced, up to 1 million characters. Images and files aren't. While nobody is signed in on the host PC's screen (it's locked, or your session is in Remote Desktop), there's no clipboard to sync with. Sync then pauses quietly and continues once you're signed in again.

The tray menu's **Send clipboard to host** and **Get clipboard from host** work at any time, also without Moonlight. Inside Remote Desktop, Windows' own clipboard sharing is used instead.

## Settings
Settings are stored in `%APPDATA%\RemoteSwitch\client.json`. The token is encrypted with Windows DPAPI for your user.

| Setting | Default | Meaning |
|---|---|---|
| Host Tailscale address | empty: entered on first start | The host PC's Tailscale IP (`100.x.y.z`), used for the agent and Remote Desktop |
| Agent port | `47800` | Must match the agent |
| Agent token | | From `install-agent.ps1` |
| Moonlight host | empty | Host name, UUID or IP as Moonlight knows it. Empty means the host Tailscale address |
| Moonlight.exe | Program Files path | Where Moonlight is installed |
| Moonlight apps / default app | Desktop, Virtual Display, Steam Big Picture | Apps listed under Moonlight in the tray menu; the default is used by Ctrl+Alt+M |
| Extra Moonlight options | `--no-absolute-mouse` | Any `Moonlight.exe stream` options (see `Moonlight.exe stream --help`) |
| Remote Desktop user | | E.g. `MicrosoftAccount\you@example.com`. RemoteSwitch never stores your Windows password |
| Use all my monitors | on | Remote Desktop on all monitors |
| Share clipboard | on | Windows' own clipboard sharing inside Remote Desktop |
| Open Remote Desktop from an .rdp file | off | The old way; shows Windows' publisher warning every time |
| Clipboard sync while streaming | on | Text sync with the host PC while Moonlight runs |
| Lock the host PC when I quit Moonlight | on | Locks the host PC when you close Moonlight yourself |
| Hotkeys | on | Ctrl+Alt+R / M / L (restart the app to apply) |

## Security
- **Network:**
  - The agent binds only to the host PC's Tailscale address and refuses non-Tailscale peers.
  - The firewall rule only allows `100.64.0.0/10` on the Tailscale adapter.
  - All traffic is encrypted by Tailscale (WireGuard).
- **Authentication:**
  - Every request needs the 256-bit token.
  - After 5 wrong tokens within a minute, the agent locks that address out for 5 minutes.
- **What the agent can do** (fixed actions only; it can't run arbitrary commands):
  - report session status
  - move a live Remote Desktop session to the screen (or the one this PC closed less than 15 seconds ago)
  - lock the screen (normal Windows lock, through the helper in your session)
  - read and write clipboard text
- **The session takeover for Moonlight:** the agent runs as SYSTEM, so moving a live Remote Desktop session to the screen needs no password. Disconnected sessions are only reattached with `-AllowReattach`. While you stream, anyone at the host PC can use your desktop. The host PC locks automatically when you quit Moonlight, and Ctrl+Alt+L locks it at any time.
- **Clipboard:**
  - Copied text travels to and from the host PC while sync is on.
  - Anyone with the token can read the host PC's clipboard text.
  - If this PC belongs to your employer or school, their rules may restrict moving data to other devices. Turn sync off when you don't need it.
- **Where the token is stored:**
  - On the host PC, only Administrators and SYSTEM can read it.
  - On this PC, it's encrypted for your Windows user. Administrators of this PC could still get at it.
- **Tighten it further** with a Tailscale access rule so only this PC can reach the agent (see below).

### Only this PC may reach the agent (Tailscale policy)
By default, every device on your Tailscale network can reach port 47800 on the host PC. They still need the token, but with a Tailscale access rule, other devices can't reach the agent at all.

Tailscale rules can only *allow*, never block. So instead of one allow-everything rule, the policy uses two:
- this PC may reach everything on the host PC
- every device may reach every TCP and UDP port **except 47800**

**1. Find the two addresses.** Run `tailscale ip -4` on each PC, or look them up in the Tailscale admin console under Machines.

**2. Edit the policy:** open the Tailscale admin console → **Access controls** → **JSON editor**. Replace the default allow-everything grant (`{"src": ["*"], "dst": ["*"], "ip": ["*"]}`) and add the `hosts` and `tests` blocks. Keep any other sections, such as `"ssh"`, as they are.

```jsonc
{
	"hosts": {
		"this-pc":      "100.x.x.x",   // the PC running the tray app
		"host-pc":      "100.y.y.y",   // the PC running the agent
		"other-device": "100.z.z.z",   // any other device of yours, used only by the tests
	},

	"grants": [
		// This PC may reach everything on the host PC, including the agent (TCP 47800).
		{"src": ["this-pc"], "dst": ["host-pc"], "ip": ["*"]},

		// Everyone keeps access to all TCP and UDP ports except 47800.
		{"src": ["*"], "dst": ["*"], "ip": ["1-47799", "47801-65535"]},
	],

	// Checked on every save; a failing test stops the save.
	"tests": [
		{"src": "this-pc",      "accept": ["host-pc:47800", "host-pc:47984", "host-pc:3389"]},
		{"src": "other-device", "accept": ["host-pc:47984", "host-pc:3389"], "deny": ["host-pc:47800"]},
	],
}
```

Notes:
- **Port ranges without a protocol** (`"1-47799"`) cover both TCP and UDP. That includes Moonlight's UDP video and audio ports (47998–48010).
- **Don't use `"udp:*"` or `"icmp:*"`** to add the other protocols. With those, the deny test fails, because port 47800 stays reachable.
- **Side effect:** ordinary ping between devices is no longer allowed, since ping is neither TCP nor UDP. Moonlight, Remote Desktop, RemoteSwitch, Taildrop and Tailscale's own connection checks are not affected.
- **If this PC's Tailscale address changes** (for example after removing it from Tailscale and adding it again), update `this-pc`. Otherwise the tray app can no longer reach the agent.

**3. Check it.** From this PC, all three ports should answer:
```powershell
47800, 47984, 3389 | ForEach-Object { "$_ " + (Test-NetConnection 100.y.y.y -Port $_ -WarningAction SilentlyContinue).TcpTestSucceeded }
```
From another device, 47800 should be closed and 3389 open. This works in Termux on Android, or in Terminal on macOS/Linux (bash):
```bash
timeout 3 bash -c '</dev/tcp/100.y.y.y/47800' && echo "47800 OPEN" || echo "47800 closed"
timeout 3 bash -c '</dev/tcp/100.y.y.y/3389'  && echo "3389 OPEN"  || echo "3389 closed"
```
macOS's own Terminal uses zsh and has no `timeout` command. There, use `nc -vz -G 3 100.y.y.y 47800` (should fail) and `nc -vz -G 3 100.y.y.y 3389` (should succeed).

## Troubleshooting
- **Nothing on the host PC answers, but Tailscale says it's online:** Tailscale's tunnel can go stale, for example after a sign-out on the host PC. Restart Tailscale on the host PC (tray icon → Exit, then start it again), or restart the PC. Turning on **Run unattended** in Tailscale on the host PC keeps it running across sign-outs.
- **Remote Desktop rejects your password:**
  - Use the username `MicrosoftAccount\you@example.com` (not this PC's username).
  - Sign in once at the host PC with the password, not the PIN.
  - Make sure the Microsoft account isn't set to passwordless.
- **Remote Desktop asks for the password every time:** Windows often doesn't use saved passwords for PCs that aren't in a company domain. That's a Windows policy on this PC, not RemoteSwitch.
- **Moonlight: "Host returned error: Permission denied (Error 403)":** in Apollo's web UI (`https://localhost:47990` on the host PC) → Clients, allow **Launch apps** for this PC.
- **Moonlight stops working after you sign out on the host PC:** Apollo must run as a Windows service (`ApolloService`), not as a program in your session.
- **The stream ends right after you sign in through Moonlight:** this happens when your session was disconnected rather than locked, for example after closing Remote Desktop without signing out. RemoteSwitch reconnects by itself (see [Moonlight](#moonlight)). If you start Moonlight without RemoteSwitch, start it again after signing in.
- **Locking the host by hand inside the stream:** use the host's Start menu → account picture → **Lock**. Win+L always locks the PC you're sitting at, not the host.
- **A message flashes too quickly to read:** record the screen with **Win+Shift+R** (Snipping Tool) and step through the video. Inside the stream, **Win+N** shows the host PC's recent notifications.
- **Clipboard sync says the host agent is an older version:** update the agent (see [Upgrading](#upgrading)).

## Logs
- This PC: `%APPDATA%\RemoteSwitch\client.log` (tray → **Open log**)
- Host PC: `%ProgramData%\RemoteSwitch\logs\agent-YYYYMMDD.log`

## Testing locally
```powershell
dotnet run --project src\Agent -- --dev
```
This binds 127.0.0.1:47800 and creates `agent.dev.json` with a token. It never moves or locks sessions (dry run) and uses this PC's own clipboard. Point a test `client.json` at `127.0.0.1`, set `$env:REMOTESWITCH_TOKEN` to the dev token, and run `RemoteSwitch.exe --config <test.json> --status`.

## Upgrading
- **Host PC:** download the new agent zip and rerun `install-agent.ps1` as administrator (with `-AllowReattach` again if you use it). It keeps the token, replaces the program and restarts the agent.
- **This PC:** replace `RemoteSwitch.exe`. Settings are kept.

## Uninstall
- **Host PC** (as administrator): `.\uninstall-agent.ps1`. Add `-RemoveData` to also delete the token and logs.
- **This PC:** delete `RemoteSwitch.exe` and `%APPDATA%\RemoteSwitch`.

## License
MIT. See [LICENSE](LICENSE).
