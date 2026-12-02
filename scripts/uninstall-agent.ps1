<#
.SYNOPSIS
  Removes the RemoteSwitch agent from the HOST PC. Run as administrator.
.PARAMETER RemoveData
  Also delete %ProgramData%\RemoteSwitch (token and logs).
#>
param([switch]$RemoveData)
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script as administrator.' }

$taskName = 'RemoteSwitch Agent'
if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
    Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    Write-Host "Removed scheduled task '$taskName'"
}
Get-Process -Name 'RemoteSwitch.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force

Get-NetFirewallRule -DisplayName 'RemoteSwitch Agent (Tailscale only)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
Write-Host 'Removed firewall rule'

$installDir = Join-Path $env:ProgramFiles 'RemoteSwitch'
if (Test-Path $installDir) { Remove-Item -Recurse -Force $installDir; Write-Host "Removed $installDir" }

if ($RemoveData) {
    $dataDir = Join-Path $env:ProgramData 'RemoteSwitch'
    if (Test-Path $dataDir) { Remove-Item -Recurse -Force $dataDir; Write-Host "Removed $dataDir" }
}
Write-Host 'RemoteSwitch agent uninstalled.'
