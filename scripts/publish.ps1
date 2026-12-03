<#
.SYNOPSIS
  Builds release versions of both parts into .\publish\.
    publish\agent\RemoteSwitch.Agent.exe   self-contained single file for the host PC (no .NET needed there)
    publish\client\RemoteSwitch.exe        tray app for the PC you connect from (uses the installed .NET 10 Desktop runtime)
  Before building it checks that every PowerShell script parses, so a broken install script can't be released.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'publish'

& (Join-Path $PSScriptRoot 'check-scripts.ps1')

dotnet publish (Join-Path $root 'src\Agent\Agent.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
    -o (Join-Path $out 'agent')
if ($LASTEXITCODE -ne 0) { throw 'Agent publish failed' }

dotnet publish (Join-Path $root 'src\Client\Client.csproj') -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=none `
    -o (Join-Path $out 'client')
if ($LASTEXITCODE -ne 0) { throw 'Client publish failed' }

Copy-Item (Join-Path $PSScriptRoot 'install-agent.ps1'), (Join-Path $PSScriptRoot 'uninstall-agent.ps1') (Join-Path $out 'agent') -Force

Write-Host ''
Write-Host "Done. Copy '$out\agent' to the host PC and run install-agent.ps1 there as administrator."
Write-Host "Run '$out\client\RemoteSwitch.exe' on this PC."
