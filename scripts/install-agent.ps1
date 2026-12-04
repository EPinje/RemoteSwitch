<#
.SYNOPSIS
  Installs the RemoteSwitch agent on the HOST PC. Run as administrator, from the folder that holds RemoteSwitch.Agent.exe.

.DESCRIPTION
  - Copies RemoteSwitch.Agent.exe to "C:\Program Files\RemoteSwitch".
  - Creates %ProgramData%\RemoteSwitch\agent.json with a new random token (kept if it already exists),
    readable only by SYSTEM and Administrators.
  - Registers a scheduled task that runs the agent as SYSTEM at startup and restarts it if it stops.
  - Opens TCP port 47800 inbound, only on the Tailscale adapter and only from Tailscale addresses (100.64.0.0/10).
  - Limits the agent to one Windows user (the one signed in on this PC now, or -User).
  - Checks that Remote Desktop is enabled (it does NOT change that setting).
  - Prints the token once, to paste into RemoteSwitch's Settings on the other PC.

.PARAMETER ShowToken
  Only print the existing token and exit.
.PARAMETER NewToken
  Replace the token with a new one (the client must then be updated).
.PARAMETER User
  The only Windows user whose sessions the agent moves to the screen and whose clipboard it shares,
  e.g. "PCNAME\name" or just "name". Default: the value already saved, else the user signed in on this
  PC's screen right now. Use -User "" to allow any user (not advised on a PC with several accounts).
.PARAMETER AllowReattach
  Let Moonlight also bring a session that was left *disconnected* back to the screen without a password.
  Off by default: then Moonlight only takes over a live Remote Desktop session, and after a disconnected one
  you sign in on the lock screen in Moonlight. Each run of this script sets the option again (on only
  when the switch is given).
.PARAMETER KeepDisconnected
  Leave a session disconnected when Remote Desktop ends, as Windows does by itself. Without this switch
  the agent moves that session back to this PC's own screen and locks it at once, so signing in through
  Moonlight is a plain unlock and the stream survives. Each run of this script sets the option again.
#>
param(
    [switch]$ShowToken,
    [switch]$NewToken,
    [switch]$AllowReattach,
    [switch]$KeepDisconnected,
    [AllowEmptyString()][string]$User,
    [int]$Port = 47800
)
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script as administrator (right-click PowerShell > Run as administrator).' }

$installDir = Join-Path $env:ProgramFiles 'RemoteSwitch'
$dataDir    = Join-Path $env:ProgramData 'RemoteSwitch'
$configPath = Join-Path $dataDir 'agent.json'
$exeName    = 'RemoteSwitch.Agent.exe'
$taskName   = 'RemoteSwitch Agent'
$ruleName   = 'RemoteSwitch Agent (Tailscale only)'

function Write-Token($token) {
    Write-Host ''
    Write-Host 'Agent token (paste into RemoteSwitch > Settings > Agent token on the other PC):' -ForegroundColor Cyan
    Write-Host "  $token" -ForegroundColor Yellow
    Write-Host 'Keep it private. Re-show it later with: .\install-agent.ps1 -ShowToken'
}

if ($ShowToken) {
    if (-not (Test-Path $configPath)) { throw "No config at $configPath. Install first." }
    Write-Token ((Get-Content $configPath -Raw | ConvertFrom-Json).token)
    return
}

# 1) Program files
$source = Join-Path $PSScriptRoot $exeName
if (-not (Test-Path $source)) { throw "$exeName not found next to this script ($PSScriptRoot). Run scripts\publish.ps1 first." }

$existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($existing) {
    Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    Get-Process -Name 'RemoteSwitch.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 1
}
New-Item -ItemType Directory -Force $installDir | Out-Null
Copy-Item $source (Join-Path $installDir $exeName) -Force
Write-Host "Installed $installDir\$exeName"

# 2) Config + token, locked down to SYSTEM and Administrators
New-Item -ItemType Directory -Force $dataDir | Out-Null
& icacls $dataDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null

$token = $null
$oldConfig = $null
if (Test-Path $configPath) { $oldConfig = Get-Content $configPath -Raw | ConvertFrom-Json }
if ($oldConfig -and -not $NewToken) { $token = $oldConfig.token }
if (-not $token) {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $token = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}
# The one user the agent serves: -User, else what is already saved, else who is signed in on the screen now.
# Every name is checked against Windows and saved the way Windows writes it ("PCNAME\name"), so a
# mistyped name is refused here instead of making the agent ignore everybody.
function Resolve-WindowsUser([string]$Name) {
    if (-not $Name) { return $null }
    try {
        $sid = (New-Object Security.Principal.NTAccount($Name)).Translate([Security.Principal.SecurityIdentifier])
        return $sid.Translate([Security.Principal.NTAccount]).Value
    } catch {
        return $null
    }
}

$allowedUser = $null
if ($PSBoundParameters.ContainsKey("User")) {
    if ($User) {
        $allowedUser = Resolve-WindowsUser $User
        if (-not $allowedUser) { $allowedUser = Resolve-WindowsUser (($User -split "\\")[-1]) }
        if (-not $allowedUser) {
            throw "Windows knows no user called `"$User`" on this PC. Use the name that whoami shows, for example: -User $(whoami)"
        }
    }
} else {
    if ($oldConfig -and ($oldConfig.PSObject.Properties.Name -contains "allowedUser") -and $oldConfig.allowedUser) {
        $allowedUser = Resolve-WindowsUser $oldConfig.allowedUser
        if (-not $allowedUser) { Write-Warning "The saved user `"$($oldConfig.allowedUser)`" does not exist on this PC; picking the signed-in user instead." }
    }
    if (-not $allowedUser) {
        # Windows can report the user on the screen as "Name\PCNAME\user"; then the last two parts are the user.
        $onScreen = [string](Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue).UserName
        $allowedUser = Resolve-WindowsUser $onScreen
        $parts = $onScreen -split "\\"
        if (-not $allowedUser -and $parts.Count -gt 2) { $allowedUser = Resolve-WindowsUser ($parts[-2] + "\" + $parts[-1]) }
    }
    if (-not $allowedUser) { $allowedUser = Resolve-WindowsUser ([Security.Principal.WindowsIdentity]::GetCurrent().Name) }
}

[ordered]@{ token = $token; port = $Port; allowReattachDisconnected = [bool]$AllowReattach; returnToScreenLocked = (-not $KeepDisconnected); allowedUser = [string]$allowedUser } |
    ConvertTo-Json | Set-Content -Path $configPath -Encoding UTF8
Write-Host "Config written to $configPath (SYSTEM/Administrators only)"
if ($allowedUser) {
    Write-Host "The agent only serves this user: $allowedUser   (change with -User)"
} else {
    Write-Warning "The agent serves ANY user on this PC. Limit it with: .\install-agent.ps1 -User NAME"
}
if ($AllowReattach) {
    Write-Warning 'Reattach is ON: Moonlight can unlock a disconnected session on the host PC screen without a password.'
} else {
    Write-Host 'Reattach is off: after a disconnected session, sign in on the lock screen in Moonlight.'
}
if ($KeepDisconnected) {
    Write-Host 'Sessions stay disconnected after Remote Desktop (-KeepDisconnected).'
} else {
    Write-Host 'After Remote Desktop ends, the session goes back to this screen, locked.'
}

# 3) Scheduled task: SYSTEM, at startup, restart if it stops
# Quoted, so the path with a space in it can never be read as "C:Program" plus arguments.
$action    = New-ScheduledTaskAction -Execute ("`"{0}`"" -f (Join-Path $installDir $exeName)) -WorkingDirectory $installDir
$trigger   = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'RemoteSwitch: lets the RemoteSwitch tray app hand the session back to the console before Moonlight streams.' -Force | Out-Null
Start-ScheduledTask -TaskName $taskName
Write-Host "Scheduled task '$taskName' registered and started"

# 4) Firewall: only the Tailscale adapter, only Tailscale addresses
Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
$tsAlias = (Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceDescription -match 'Tailscale' -or $_.Name -match 'Tailscale' } | Select-Object -First 1).Name
$fwArgs = @{
    DisplayName   = $ruleName
    Direction     = 'Inbound'
    Action        = 'Allow'
    Protocol      = 'TCP'
    LocalPort     = $Port
    RemoteAddress = '100.64.0.0/10'
    Program       = (Join-Path $installDir $exeName)
    Profile       = 'Any'
}
if ($tsAlias) { $fwArgs.InterfaceAlias = $tsAlias } else { Write-Warning 'Tailscale adapter not found; the rule is limited to Tailscale addresses only.' }
New-NetFirewallRule @fwArgs | Out-Null
Write-Host "Firewall rule '$ruleName' added (TCP $Port from 100.64.0.0/10)"

# 5) Remote Desktop check (no changes)
$deny = (Get-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -ErrorAction SilentlyContinue).fDenyTSConnections
if ($deny -ne 0) {
    Write-Warning 'Remote Desktop is OFF. Turn it on in Settings > System > Remote Desktop, or RemoteSwitch cannot connect with Remote Desktop.'
} else {
    Write-Host 'Remote Desktop is enabled.'
}

# 6) Quick self-check
Start-Sleep -Seconds 3
$ts = (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -like '100.*' -and $_.InterfaceAlias -eq $tsAlias } | Select-Object -First 1).IPAddress
if ($ts) {
    try {
        $s = Invoke-RestMethod -Uri "http://$($ts):$Port/status" -Headers @{ Authorization = "Bearer $token" } -TimeoutSec 5
        Write-Host "Agent $($s.agentVersion) answers on http://$($ts):$Port (signed in on the screen: $($s.consoleUser))" -ForegroundColor Green
        if ($allowedUser -and $s.consoleUser -and ($s.consoleUser -ne $allowedUser) -and (($s.consoleUser -split "\\")[-1] -ne $allowedUser)) {
            Write-Warning "The user on the screen ($($s.consoleUser)) is not the allowed user ($allowedUser). RemoteSwitch will not act for them. Fix with: .\install-agent.ps1 -User NAME"
        }
    } catch {
        Write-Warning "Agent did not answer yet on $($ts):$Port. Check $dataDir\logs."
    }
}

Write-Token $token
