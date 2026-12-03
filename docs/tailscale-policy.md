# Only this PC may reach the agent (Tailscale policy)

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

