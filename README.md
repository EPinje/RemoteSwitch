# RemoteSwitch

RemoteSwitch is a small Windows tray app that controls your home PC over Tailscale with two modes, switched with one hotkey:

- **Work:** Windows Remote Desktop across all your monitors.
- **Play:** game streaming with Moonlight and Apollo.

It also syncs clipboard text while you stream, and can lock the home PC when you're done.

```
 this PC (tray app)                               home PC
 ──────────────────                               ───────
 Work ─► mstsc /v: /multimon ───────────────────► Remote Desktop :3389
 Play ─► POST /to-console ──┐                     
 Lock ─► POST /lock ────────┼── Tailscale ──────► RemoteSwitch agent :47800 (SYSTEM)
 Clipboard ◄─► /clipboard ──┘                       └─ clipboard companion (in your session)
 Play ─► Moonlight stream ──────────────────────► Apollo :47984-48010
```

**Why the agent is needed:** while you're connected with Remote Desktop, your Windows session belongs to that connection, and the home PC's own screen shows the lock screen. Moonlight streams the home PC's own screen, so it would show that lock screen. The agent moves your live Remote Desktop session back to the screen first, so Play opens straight on your desktop. The agent also provides the lock action and clipboard access, both described below.

## Parts

| Part | Runs on | What it does |
|---|---|---|
| `src/Client` → `RemoteSwitch.exe` | this PC | Tray app: Work, Play, Lock, clipboard sync, status and settings |
| `src/Agent` → `RemoteSwitch.Agent.exe` | home PC | Small HTTP service on the Tailscale address, port 47800. It runs as SYSTEM and starts a clipboard companion inside your session when needed |
| `src/Shared` | both | Protocol types |
| `scripts/` | | `publish.ps1`, `install-agent.ps1`, `uninstall-agent.ps1` |

## Requirements
- Tailscale on both PCs, signed in to the same account.
- **Home PC:**
  - Windows Pro or higher, with Remote Desktop turned on (Settings → System → Remote Desktop)
  - Apollo installed as a service, with this PC paired in Moonlight and allowed to **Launch apps** in Apollo's client permissions
- **This PC:** Moonlight and the .NET 10 Desktop Runtime.

## Setup

### 1. Get the programs
Either download both zips from the latest GitHub release, or build them yourself:
```powershell
.\scripts\publish.ps1
```
That creates `publish\agent`, which is self-contained and needs no .NET on the home PC, and `publish\client`.

### 2. Home PC
Copy the agent folder to the home PC. Then run this in an **administrator** PowerShell inside that folder:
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

**Optional, `-AllowReattach`:** see [Play](#play) for what this changes. It's off by default.

### 3. This PC
1. Run `RemoteSwitch.exe`. Settings opens the first time.
2. Paste the token, click **Test connection**, then **Save**.
3. Set **Remote Desktop user** to your home login, e.g. `MicrosoftAccount\you@example.com`.
4. To start RemoteSwitch with Windows, put a shortcut to it in `shell:startup`.

## Use

| Action | Hotkey | What happens |
|---|---|---|
| **Work** | Ctrl+Alt+W, or double-click the tray icon | Closes Moonlight and starts Remote Desktop directly on all monitors |
| **Play** | Ctrl+Alt+P (default app), or tray → Play → app | Brings your session back to the home PC's own screen if needed, closes Remote Desktop and starts Moonlight in the chosen app |
| **Lock home PC** | Ctrl+Alt+L | Closes Moonlight and locks the home PC's screen |
| Home status… | | Shows who is signed in on the home screen, whether Remote Desktop is active, and whether Apollo runs |

**One-shot commands** (for shortcuts): `RemoteSwitch.exe --work`, `--play "Virtual Display"`, `--lock` and `--status`.

### Work
Work starts Remote Desktop with `mstsc /v:<address> /multimon`, not from a `.rdp` file, so Windows doesn't show its "Unknown publisher" security warning. Windows shows that warning every time an unsigned `.rdp` file is opened, and resets the clipboard checkbox each time.

Before connecting, RemoteSwitch:
- writes your clipboard and monitor choices into your own `Documents\Default.rdp`, keeping its other settings
- saves the Remote Desktop user as Remote Desktop's suggested username for that address

You then only enter your password.

### Play
- **Right after a live Remote Desktop session:** Play moves that session to the home PC's own screen, so Moonlight opens on your desktop without signing in.
- **After a session that was left disconnected** (you closed Remote Desktop without signing out), Play does **not** unlock it by default. Moonlight shows the lock screen, and you sign in with your PIN or password, as at the PC. This stops a session from hours ago from suddenly appearing unlocked on the home screen.

  To let Play unlock such a session too, install the agent with `-AllowReattach`.
- **With Moonlight only** (no Remote Desktop before), Play just starts Moonlight.

### Lock home PC
Lock disconnects your session from the home PC's own screen. Windows then shows the lock screen, and getting back in needs your password or PIN, either at the PC or through Moonlight.

**Automatic lock:** when you quit Moonlight yourself, RemoteSwitch locks the home PC automatically, and a short notice confirms it. This is on by default; turn it off with **Lock the home PC when I quit Moonlight** in Settings. It doesn't lock when RemoteSwitch closes Moonlight itself to switch: Work mode hands the session to Remote Desktop, and Play restarts Moonlight. Ctrl+Alt+L locks at any time.

### Clipboard sync
While Moonlight is running and **Clipboard sync while streaming** is checked in the tray menu (on by default), copied **text** syncs both ways within about a second:
- This PC → home: sent as soon as you copy.
- Home → this PC: the home clipboard is checked every second.

Only text is synced, up to 1 million characters. Images and files aren't. While nobody is signed in on the home PC's screen (it's locked, or your session is in Remote Desktop), there's no clipboard to sync with. Sync then pauses quietly and continues once you're signed in again. The tray menu's **Send clipboard to home** and **Get clipboard from home** work at any time, also without Moonlight. Inside Remote Desktop, Windows' own clipboard sharing is used instead.

## Settings
Settings are stored in `%APPDATA%\RemoteSwitch\client.json`. The token is encrypted with Windows DPAPI for your user.

| Setting | Default | Meaning |
|---|---|---|
| Home Tailscale address | empty: entered on first start | The home PC's Tailscale IP, used for the agent and Remote Desktop |
| Agent port | `47800` | Must match the agent |
| Agent token | | From `install-agent.ps1` |
| Moonlight host | Tailscale IP | Host name, UUID or IP as Moonlight knows it |
| Moonlight.exe | Program Files path | Where Moonlight is installed |
| Play apps / default app | Desktop, Virtual Display, Steam Big Picture | Apps listed under Play; the default is used by Ctrl+Alt+P |
| Extra Moonlight options | `--no-absolute-mouse` | Any `Moonlight.exe stream` options (see `Moonlight.exe stream --help`) |
| Remote Desktop user | | E.g. `MicrosoftAccount\you@example.com`. RemoteSwitch never stores your Windows password |
| Use all my monitors | on | Remote Desktop on all monitors |
| Share clipboard | on | Windows' own clipboard sharing inside Remote Desktop |
| Open Work mode from an .rdp file | off | The old way; shows Windows' publisher warning every time |
| Clipboard sync while streaming | on | Text sync with the home PC while Moonlight runs |
| Lock the home PC when I quit Moonlight | on | Locks the home PC when you close Moonlight yourself |
| Hotkeys | on | Ctrl+Alt+W / P / L (restart the app to apply) |

## Security
- **Network:**
  - The agent binds only to the home PC's Tailscale address and refuses non-Tailscale peers.
  - The firewall rule only allows `100.64.0.0/10` on the Tailscale adapter.
  - All traffic is encrypted by Tailscale (WireGuard).
- **Authentication:**
  - Every request needs the 256-bit token.
  - After 5 wrong tokens within a minute, the agent locks that address out for 5 minutes.
- **What the agent can do** (fixed actions only; it can't run arbitrary commands):
  - report session status
  - move a live Remote Desktop session to the screen
  - lock the screen
  - read and write clipboard text
- **The session takeover in Play:** the agent runs as SYSTEM, so moving a live Remote Desktop session to the screen needs no password. Disconnected sessions are only reattached with `-AllowReattach`. While you stream, anyone at the home PC can use your desktop. The home PC locks automatically when you quit Moonlight, and Ctrl+Alt+L locks it at any time.
- **Clipboard:**
  - Copied text travels to and from the home PC while sync is on.
  - Anyone with the token can read the home PC's clipboard text.
  - If this is a work PC, your employer's rules may restrict moving work data to personal devices. Turn sync off when you don't need it.
- **Where the token is stored:**
  - At home, only Administrators and SYSTEM can read it.
  - On this PC, it's encrypted for your Windows user. Administrators of this PC could still get at it.
- **Tighten it further** with a Tailscale access rule so only this PC can reach port 47800 on the home PC.

## Troubleshooting
- **Nothing on the home PC answers, but Tailscale says it's online:** Tailscale's tunnel can go stale, for example after a sign-out at home. Restart Tailscale on the home PC (tray icon → Exit, then start it again), or restart the PC. Turning on **Run unattended** in Tailscale at home keeps it running across sign-outs.
- **Remote Desktop rejects your password:**
  - Use the username `MicrosoftAccount\you@example.com` (not this PC's username).
  - Sign in once at the home PC with the password, not the PIN.
  - Make sure the Microsoft account isn't set to passwordless.
- **Remote Desktop asks for the password every time:** Windows often doesn't use saved passwords for home PCs that aren't in a company domain. That's a Windows policy on this PC, not RemoteSwitch.
- **Moonlight: "Host returned error: Permission denied (Error 403)":** in Apollo's web UI (`https://localhost:47990` on the home PC) → Clients, allow **Launch apps** for this PC.
- **Moonlight stops working after you sign out at home:** Apollo must run as a Windows service (`ApolloService`), not as a program in your session.
- **Clipboard sync says the home agent is an older version:** update the agent (see [Upgrading](#upgrading)).

## Logs
- This PC: `%APPDATA%\RemoteSwitch\client.log` (tray → **Open log**)
- Home PC: `%ProgramData%\RemoteSwitch\logs\agent-YYYYMMDD.log`

## Testing locally
```powershell
dotnet run --project src\Agent -- --dev
```
This binds 127.0.0.1:47800 and creates `agent.dev.json` with a token. It never moves or locks sessions (dry run) and uses this PC's own clipboard. Point a test `client.json` at `127.0.0.1`, set `$env:REMOTESWITCH_TOKEN` to the dev token, and run `RemoteSwitch.exe --config <test.json> --status`.

## Upgrading
- **Home PC:** download the new agent zip and rerun `install-agent.ps1` as administrator (with `-AllowReattach` again if you use it). It keeps the token, replaces the program and restarts the agent.
- **This PC:** replace `RemoteSwitch.exe`. Settings are kept.

## Uninstall
- **Home PC** (as administrator): `.\uninstall-agent.ps1`. Add `-RemoveData` to also delete the token and logs.
- **This PC:** delete `RemoteSwitch.exe` and `%APPDATA%\RemoteSwitch`.
