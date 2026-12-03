<#
.SYNOPSIS
  Checks that every PowerShell script in this folder parses. Run by publish.ps1 and by the GitHub build.
  (A stray apostrophe once made install-agent.ps1 unreadable; this catches that before a release.)
#>
$ErrorActionPreference = 'Stop'
$failed = $false
foreach ($f in Get-ChildItem $PSScriptRoot -Filter *.ps1) {
    $tokens = $null; $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$tokens, [ref]$errors)
    if ($errors.Count) {
        $failed = $true
        foreach ($e in $errors) { Write-Host "$($f.Name) line $($e.Extent.StartLineNumber): $($e.Message)" -ForegroundColor Red }
    } else {
        Write-Host "$($f.Name): OK"
    }
}
if ($failed) { throw 'A script does not parse. Fix it before building.' }
