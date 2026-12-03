# Troubleshooting

## Connection
- **Nothing on the host PC answers, but Tailscale says it's online:** Tailscale's tunnel can go stale, for example after a sign-out on the host PC. Restart Tailscale on the host PC (tray icon → Exit, then start it again), or restart the PC. Turning on **Run unattended** in Tailscale on the host PC keeps it running across sign-outs.
- **"Tailscale is not connected on this PC":** RemoteSwitch only talks to the agent through Tailscale. Connect Tailscale on this PC and try again.
- **Host status says the agent and this app are different versions:** update the older one (see [Upgrading](../README.md#upgrading)). The agent's version shows as "older than 0.4.0" for agents before 0.4.0.

## Remote Desktop
- **Remote Desktop rejects your password:**
  - Use the username `MicrosoftAccount\you@example.com` (not this PC's username).
  - Sign in once at the host PC with the password, not the PIN.
  - Make sure the Microsoft account isn't set to passwordless.
- **Remote Desktop asks for the password every time:** Windows often doesn't use saved passwords for PCs that aren't in a company domain. That's a Windows policy on this PC, not RemoteSwitch.
- **"Your credentials did not work … does not allow the use of saved credentials":** remove the saved entry in **Credential Manager → Windows Credentials → `TERMSRV/<address>`**, and don't tick "Remember me".

## Moonlight
- **"Host returned error: Permission denied (Error 403)":** in Apollo's web UI (`https://localhost:47990` on the host PC) → Clients, allow **Launch apps** for this PC.
- **Moonlight stops working after you sign out on the host PC:** Apollo must run as a Windows service (`ApolloService`), not as a program in your session.
- **The stream ends right after you sign in through Moonlight:** this happens when your session was disconnected rather than locked, for example after closing Remote Desktop without signing out. RemoteSwitch reconnects by itself. If you start Moonlight without RemoteSwitch, start it again after signing in.
- **The host PC's own screen stays black after streaming:** Apollo keeps the streamed app, and with it the virtual display, running after Moonlight disconnects. Turn on **Quit app on host PC after ending stream** in Moonlight's settings. To recover without restarting: quit the app in Apollo's web UI, or press Win+P → "PC screen only" on the host PC.
- **Locking the host by hand inside the stream:** use the host's Start menu → account picture → **Lock**. Win+L always locks the PC you're sitting at, not the host.
- **The host PC locked itself during a stream:** the agent heard nothing from the tray app for 45 seconds, for example after a network drop or when the tray app was closed. Sign in on the lock screen; the stream continues.
- **A message flashes too quickly to read:** record the screen with **Win+Shift+R** (Snipping Tool) and step through the video. Inside the stream, **Win+N** shows the host PC's recent notifications.

## Clipboard
- **A password I copied doesn't arrive on the other PC:** that's on purpose. Content that the copying app marks as private, as password managers do, is never synced.
- **No clipboard sync for a Moonlight I started myself:** by default sync only runs for Moonlight started by RemoteSwitch. Turn on **Also sync the clipboard for a Moonlight I started myself** in Settings.
- **"Another user is signed in on the host PC's screen":** the agent only serves the user chosen at install. Change it with `.\install-agent.ps1 -User NAME` on the host PC.

## Hotkeys
- **A hotkey does nothing:** another program may own that combination, or Moonlight has captured the keyboard (fullscreen). Change the hotkeys in Settings, then restart RemoteSwitch.
