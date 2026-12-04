<#
.SYNOPSIS
    Removes AI Copilot for Revit 2027 for the current Windows user.

.DESCRIPTION
    Removes from %APPDATA%\Autodesk\Revit\Addins\2027\ the manifest RevitCopilot.addin, the folder RevitCopilot\ and
    any RevitCopilot.new / RevitCopilot.old-<timestamp> / RevitCopilot.addin.new left by install.ps1.

    - The manifest goes first, so Revit no longer loads the add-in at its next start even when a file is still in use.
    - While Revit runs with the add-in loaded, its DLLs are locked: those files are kept and listed; close Revit and run
      this script again. (-WhatIf still previews.)
    - -RemoveUserData also deletes %LOCALAPPDATA%\RevitCopilot (or REVITCOPILOT_HOME): panel settings, logs, knowledge
      (rules, style, recipes, lessons, recordings), job journals, checkpoints, saved plans and the CLIs' private
      working folders. Exports in Documents\RevitCopilot Exports are never deleted.
    - Never touches Revit's settings and never touches the Claude Code / Codex / Gemini installations, logins or
      configuration.

    Supports -WhatIf and -Confirm.

.PARAMETER AddinsDir
    Add-in folder (default %APPDATA%\Autodesk\Revit\Addins\2027).

.PARAMETER RemoveUserData
    Also delete %LOCALAPPDATA%\RevitCopilot.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -WhatIf
    powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1
    powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -RemoveUserData
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string] $AddinsDir = '',
    [switch] $RemoveUserData
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$manifestName = 'RevitCopilot.addin'
$folderName = 'RevitCopilot'
if (-not $AddinsDir) { $AddinsDir = Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2027' }

$revit = @(Get-Process -Name 'Revit' -ErrorAction SilentlyContinue)
if ($revit.Count -gt 0) {
    Write-Warning "Revit is running (Revit.exe, process $($revit.Id -join ', ')). Files it has loaded cannot be removed until it is closed."
}

$leftOver = @()
$found = 0

foreach ($file in @((Join-Path $AddinsDir $manifestName), (Join-Path $AddinsDir "$manifestName.new"))) {
    if (Test-Path -LiteralPath $file) {
        $found++
        if ($PSCmdlet.ShouldProcess($file, 'Remove the add-in manifest')) {
            try { Remove-Item -LiteralPath $file -Force }
            catch { $leftOver += $file }
        }
    }
}

$folders = @(Get-ChildItem -LiteralPath $AddinsDir -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -eq $folderName -or $_.Name -eq "$folderName.new" -or $_.Name -like "$folderName.old-*" })
foreach ($folder in $folders) {
    $found++
    if ($PSCmdlet.ShouldProcess($folder.FullName, 'Remove the add-in files')) {
        try { Remove-Item -LiteralPath $folder.FullName -Recurse -Force }
        catch { $leftOver += $folder.FullName }
    }
}

if ($found -eq 0) {
    Write-Host "No AI Copilot add-in in $AddinsDir."
}

if ($RemoveUserData) {
    $dataDir = if ($env:REVITCOPILOT_HOME) { $env:REVITCOPILOT_HOME } else { Join-Path $env:LOCALAPPDATA 'RevitCopilot' }
    if (Test-Path -LiteralPath $dataDir) {
        if ($PSCmdlet.ShouldProcess($dataDir, 'Remove settings, logs, knowledge, journals, checkpoints and working folders')) {
            try { Remove-Item -LiteralPath $dataDir -Recurse -Force }
            catch { $leftOver += $dataDir }
        }
    }
    else {
        Write-Host "No user data at $dataDir."
    }
}

$allUsers = Join-Path $env:ProgramData "Autodesk\Revit\Addins\2027\$manifestName"
if (Test-Path -LiteralPath $allUsers) {
    Write-Warning "A copy for all users remains ('$allUsers'; not removed: administrator rights needed)."
}

Write-Host ''
if ($WhatIfPreference) {
    Write-Host 'WhatIf: nothing was changed.' -ForegroundColor Green
}
elseif ($leftOver.Count -gt 0) {
    Write-Warning ('Still in use and kept: ' + ($leftOver -join ', '))
    Write-Host 'Close Revit and any program using RevitCopilotMcp.exe (Claude Desktop, a CLI session), then run this script again.' -ForegroundColor Yellow
}
else {
    Write-Host 'AI Copilot for Revit 2027 was removed. Revit no longer loads it at its next start.' -ForegroundColor Green
}
