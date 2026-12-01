# RemoteSwitch

One-click switching between **Work** (Windows Remote Desktop across all monitors) and **Play** (Moonlight/Apollo game streaming) to your home PC over Tailscale.

The problem it solves: after a Remote Desktop session, the home PC's own screen is locked, so Moonlight streams a lock screen. **Play** mode first asks a small helper on the home PC to hand the session back to its screen (`tscon … /dest:console`), then starts Moonlight.

```
 this PC (tray app)                         home PC
 ─────────────────                          ───────
 Work  ──► mstsc (all monitors) ─────────►  Remote Desktop :3389
 Play  ──► POST /to-console ──Tailscale──►  RemoteSwitch agent :47800 ─► tscon → console
       ──► Moonlight stream ─────────────►  Apollo :47984-48010
```

## Parts

| Part | Runs on | What |
|---|---|---|
| `src/Client` → `RemoteSwitch.exe` | this PC | Tray app: Work / Play / Status / Settings, hotkeys Ctrl+Alt+W and Ctrl+Alt+P |
| `src/Agent` → `RemoteSwitch.Agent.exe` | home PC | Tiny HTTP helper on the Tailscale address only, port 47800, token required |
| `src/Shared` | both | Protocol types |
| `scripts/` | | `publish.ps1`, `install-agent.ps1`, `uninstall-agent.ps1` |

## Setup

### 1. Build (on this PC)
```powershell
.\scripts\publish.ps1
```
This creates `publish\agent` (self-contained, needs no .NET at home) and `publish\client`.

### 2. Home PC (once)
1. Turn on Remote Desktop: **Settings → System → Remote Desktop**.
2. Copy the `publish\agent` folder to the home PC.
3. In an **administrator** PowerShell inside that folder:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install-agent.ps1
   ```
   This prints a **token** at the end. Show it again later with `.\install-agent.ps1 -ShowToken`.

### 3. This PC
1. Run `publish\client\RemoteSwitch.exe`. Settings opens the first time.
2. Paste the token, click **Test connection**, then **Save**.
3. To start it with Windows, put a shortcut to `RemoteSwitch.exe` in `shell:startup`.

## Use

- **Work:** Ctrl+Alt+W, double-click the tray icon, or tray menu → *Work*. Closes Moonlight and opens Remote Desktop on all monitors.
- **Play:** Ctrl+Alt+P (default app) or tray menu → *Play → Desktop / Virtual Display / Steam Big Picture*. Hands the session back to the home screen, closes the Remote Desktop window and starts Moonlight.
- **Home status…:** shows who is signed in on the home screen, whether Remote Desktop is active, and whether Apollo is running.

There are also one-shot commands for shortcuts: `RemoteSwitch.exe --work`, `--play "Virtual Display"` and `--status`.

## Settings
These are stored in `%APPDATA%\RemoteSwitch\client.json`; the token is encrypted with Windows DPAPI for your user.
- **Moonlight host:** defaults to the Tailscale IP. It can also be the host's name or UUID.
- **Extra Moonlight options:** any `Moonlight.exe stream` options, e.g. `--no-absolute-mouse --performance-overlay --display-mode fullscreen`. Run `Moonlight.exe stream --help` for the full list.
- **Remote Desktop user:** optional. The Windows password is never stored by RemoteSwitch; Windows asks for it or uses its own saved credentials.

## Security
- The agent binds **only** to the home PC's Tailscale address. It refuses non-Tailscale peers, and the firewall rule allows only `100.64.0.0/10` on the Tailscale adapter.
- Every request needs the 256-bit token. After 5 wrong tokens in a minute, the agent locks that address out for 5 minutes.
- The agent can only do two fixed things: report session status, and move a session to the console. It cannot run arbitrary commands.
- Traffic is encrypted by Tailscale (WireGuard).

## Logs
- Client: `%APPDATA%\RemoteSwitch\client.log` (tray menu → *Open log*)
- Agent: `%ProgramData%\RemoteSwitch\logs\agent-YYYYMMDD.log`

## Testing locally
```powershell
dotnet run --project src\Agent -- --dev
```
This binds 127.0.0.1:47800, creates `agent.dev.json` with a token and never runs `tscon`. Point a test `client.json` at `127.0.0.1`, set `$env:REMOTESWITCH_TOKEN` to the dev token, and run `RemoteSwitch.exe --config <test.json> --status`.

## Uninstall
- Home PC (admin): `.\uninstall-agent.ps1` (add `-RemoveData` to delete the token and logs too).
- This PC: delete the program folder and `%APPDATA%\RemoteSwitch`.
