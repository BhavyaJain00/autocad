<#
.SYNOPSIS
    Installs AI Copilot for Revit 2027 for the current Windows user.

.DESCRIPTION
    Copies the package made by scripts\build.ps1 (dist\RevitCopilot, or a RevitCopilot-<version>.zip) to

        %APPDATA%\Autodesk\Revit\Addins\2027\
            RevitCopilot.addin                  the add-in manifest Revit reads at start-up
            RevitCopilot\RevitCopilot.Plugin.dll ... the add-in
            RevitCopilot\bridge\RevitCopilotMcp.exe  the Revit MCP server the AI CLIs start

    Revit 2027 loads it at its next start. No administrator rights are needed.

    - Revit only loads add-ins when it starts, so installing while Revit runs is fine as long as nothing of the
      installed copy is in use: the new version is used after Revit is restarted. It refuses only when Revit
      (Revit.exe) is running AND the installed RevitCopilot.Plugin.dll is loaded (locked): close Revit first then.
    - Refuses while the installed RevitCopilotMcp.exe is running (for example started by your own Claude Desktop).
    - Copies into a staging folder first and swaps it in only when the copy is complete, so a failed copy never leaves
      a half-installed add-in; the manifest is written last.
    - Removes the "downloaded from the internet" mark from the files (Unblock-File), without which .NET refuses them.
    - Warns about a second copy in the all-users add-in folder (C:\ProgramData\Autodesk\Revit\Addins\2027).
    - Never starts, stops or changes Revit or its settings. Never touches the Claude Code / Codex / Gemini
      installations, logins or configuration.

    Supports -WhatIf (shows every action, changes nothing) and -Confirm.

.PARAMETER Source
    The package folder (holding RevitCopilot.addin and RevitCopilot\) or a .zip made by build.ps1 -Zip
    (default <repo>\dist\RevitCopilot).

.PARAMETER AddinsDir
    Target add-in folder (default %APPDATA%\Autodesk\Revit\Addins\2027).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -WhatIf
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1
    powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -Source C:\Downloads\RevitCopilot-0.1.0.zip
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Alias('BundlePath', 'PackagePath')]
    [string] $Source = '',
    [string] $AddinsDir = ''
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$manifestName = 'RevitCopilot.addin'
$folderName = 'RevitCopilot'
if (-not $Source) { $Source = Join-Path (Split-Path $PSScriptRoot -Parent) 'dist\RevitCopilot' }
if (-not $AddinsDir) { $AddinsDir = Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2027' }
$targetFolder = Join-Path $AddinsDir $folderName
$targetManifest = Join-Path $AddinsDir $manifestName
$stagingFolder = "$targetFolder.new"
$stagingManifest = "$targetManifest.new"

function Write-Step([string] $text) { Write-Host "==> $text" -ForegroundColor Cyan }

# True when the file exists and cannot be opened exclusively (Revit has loaded it, or another program holds it).
function Test-FileLocked([string] $path) {
    if (-not (Test-Path -LiteralPath $path)) { return $false }
    try {
        $stream = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        $stream.Dispose()
        return $false
    }
    catch {
        # A read-only file (UnauthorizedAccessException) is not a lock; a sharing violation (IOException) is.
        $inner = $_.Exception
        while ($inner.InnerException) { $inner = $inner.InnerException }
        return -not ($inner -is [System.UnauthorizedAccessException])
    }
}

# ---------- source ----------
if (-not (Test-Path -LiteralPath $Source)) {
    $message = "No package at '$Source'. Run scripts\build.ps1 first (it writes dist\RevitCopilot)."
    if ($WhatIfPreference) {
        Write-Warning $message
        Write-Host "WhatIf: would install $manifestName and $folderName\ into $AddinsDir."
        Write-Host 'WhatIf: nothing was changed.' -ForegroundColor Green
        return
    }
    throw $message
}

$extracted = $null
try {
    if ((Get-Item -LiteralPath $Source).PSIsContainer) {
        $sourceRoot = (Resolve-Path -LiteralPath $Source).Path
    }
    else {
        if ([System.IO.Path]::GetExtension($Source) -ne '.zip') { throw "'$Source' is neither a package folder nor a .zip." }
        # Extracted to a temporary folder, also under -WhatIf so the preview can check the contents. .NET's ZipFile is
        # used because Expand-Archive of Windows PowerShell 5.1 fails when the caller runs with -WhatIf.
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $extracted = Join-Path ([System.IO.Path]::GetTempPath()) ('RevitCopilot-install-' + [Guid]::NewGuid().ToString('N'))
        [System.IO.Directory]::CreateDirectory($extracted) | Out-Null
        [System.IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $Source).Path, $extracted)
        $manifestFile = Get-ChildItem -LiteralPath $extracted -Recurse -Filter $manifestName | Select-Object -First 1
        if (-not $manifestFile) { throw "The zip '$Source' contains no $manifestName." }
        $sourceRoot = $manifestFile.DirectoryName
    }

    foreach ($required in @($manifestName, "$folderName\RevitCopilot.Plugin.dll", "$folderName\RevitCopilot.Core.dll", "$folderName\bridge\RevitCopilotMcp.exe")) {
        if (-not (Test-Path -LiteralPath (Join-Path $sourceRoot $required))) {
            throw "The package in '$sourceRoot' has no $required. Run scripts\build.ps1 again."
        }
    }

    $version = (Get-Item -LiteralPath (Join-Path $sourceRoot "$folderName\RevitCopilot.Plugin.dll")).VersionInfo.ProductVersion
    if (-not $version) { $version = '0.0.0' }
    $version = ($version -split '\+')[0]

    Write-Step "Installing AI Copilot for Revit 2027 $version"
    Write-Host "  from  $sourceRoot"
    Write-Host "  to    $AddinsDir"

    # ---------- refuse while in use ----------
    $revit = @(Get-Process -Name 'Revit' -ErrorAction SilentlyContinue)
    $installedDll = Join-Path $targetFolder 'RevitCopilot.Plugin.dll'
    if ($revit.Count -gt 0 -and (Test-FileLocked $installedDll)) {
        $message = "Revit is running (Revit.exe, process $($revit.Id -join ', ')) with the installed AI Copilot loaded ($installedDll is in use). Close Revit, then run the installer again."
        if ($WhatIfPreference) { Write-Warning "$message (WhatIf: preview only.)" } else { throw $message }
    }

    $bridgeInUse = @(Get-Process -Name 'RevitCopilotMcp' -ErrorAction SilentlyContinue | Where-Object {
            $path = $null
            try { $path = $_.Path } catch { $path = $null }
            $path -and $path.StartsWith($targetFolder + '\', [System.StringComparison]::OrdinalIgnoreCase)
        })
    if ($bridgeInUse.Count -gt 0) {
        $message = "The installed RevitCopilotMcp.exe is running (process $($bridgeInUse.Id -join ', ')), probably started by Claude Desktop or a CLI session that uses it. Close that program, then run the installer again."
        if ($WhatIfPreference) { Write-Warning "$message (WhatIf: preview only.)" } else { throw $message }
    }

    # ---------- other copies ----------
    $allUsers = Join-Path $env:ProgramData "Autodesk\Revit\Addins\2027\$manifestName"
    if (Test-Path -LiteralPath $allUsers) {
        Write-Warning "Another copy is installed for all users ('$allUsers'). Revit would load both; remove one of them (administrator rights needed for that folder)."
    }

    # ---------- copy (staging, then swap) ----------
    if (-not (Test-Path -LiteralPath $AddinsDir)) {
        if ($PSCmdlet.ShouldProcess($AddinsDir, 'Create the Revit 2027 add-in folder')) {
            New-Item -ItemType Directory -Path $AddinsDir -Force | Out-Null
        }
    }

    if ($PSCmdlet.ShouldProcess($stagingFolder, "Copy the add-in files from $(Join-Path $sourceRoot $folderName)")) {
        if (Test-Path -LiteralPath $stagingFolder) { Remove-Item -LiteralPath $stagingFolder -Recurse -Force }
        Copy-Item -LiteralPath (Join-Path $sourceRoot $folderName) -Destination $stagingFolder -Recurse -Force
        Get-ChildItem -LiteralPath $stagingFolder -Recurse -File | Unblock-File
    }
    if ($PSCmdlet.ShouldProcess($stagingManifest, 'Copy the add-in manifest')) {
        Copy-Item -LiteralPath (Join-Path $sourceRoot $manifestName) -Destination $stagingManifest -Force
        Unblock-File -LiteralPath $stagingManifest
    }

    $backup = $null
    if (Test-Path -LiteralPath $targetFolder) {
        $backup = "$targetFolder.old-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        if ($PSCmdlet.ShouldProcess($targetFolder, 'Move the previous installation aside')) {
            try {
                Rename-Item -LiteralPath $targetFolder -NewName (Split-Path $backup -Leaf)
            }
            catch {
                Remove-Item -LiteralPath $stagingFolder -Recurse -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $stagingManifest -Force -ErrorAction SilentlyContinue
                throw "The installed add-in folder '$targetFolder' is in use (Revit or RevitCopilotMcp.exe has it open). Close Revit, then run the installer again. ($($_.Exception.Message))"
            }
        }
    }

    if ($PSCmdlet.ShouldProcess($targetFolder, 'Activate the new add-in files')) {
        try {
            Rename-Item -LiteralPath $stagingFolder -NewName $folderName
        }
        catch {
            # Put the previous installation back so Revit still finds a complete add-in.
            if ($backup -and (Test-Path -LiteralPath $backup) -and -not (Test-Path -LiteralPath $targetFolder)) {
                Rename-Item -LiteralPath $backup -NewName $folderName
            }
            throw
        }
    }

    if ($PSCmdlet.ShouldProcess($targetManifest, 'Activate the add-in manifest')) {
        Move-Item -LiteralPath $stagingManifest -Destination $targetManifest -Force
    }

    # ---------- clean up older copies ----------
    $leftovers = @(Get-ChildItem -LiteralPath $AddinsDir -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like "$folderName.old-*" })
    foreach ($folder in $leftovers) {
        if ($PSCmdlet.ShouldProcess($folder.FullName, 'Remove the previous installation')) {
            try { Remove-Item -LiteralPath $folder.FullName -Recurse -Force }
            catch { Write-Warning "Could not remove $($folder.FullName) (still in use?): $($_.Exception.Message)" }
        }
    }

    # ---------- environment hints (read-only) ----------
    $runtimeOk = $false
    $runtimeFolder = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.NETCore.App'
    if (Test-Path -LiteralPath $runtimeFolder) {
        $runtimeOk = [bool](Get-ChildItem -LiteralPath $runtimeFolder -Directory | Where-Object { $_.Name -like '10.*' })
    }
    if (-not $runtimeOk) {
        Write-Warning 'No .NET 10 runtime in Program Files\dotnet. RevitCopilotMcp.exe normally runs on the runtime Revit 2027 uses; if the panel says the Revit connector cannot start, install ".NET Runtime 10" from https://dotnet.microsoft.com/download/dotnet/10.0.'
    }

    foreach ($cli in @('claude', 'codex', 'gemini')) {
        if (-not (Get-Command $cli -ErrorAction SilentlyContinue)) {
            Write-Warning "'$cli' is not on PATH: that provider shows as 'Not installed' in the panel (see docs\USER-GUIDE.md)."
        }
    }

    Write-Host ''
    if ($WhatIfPreference) {
        Write-Host 'WhatIf: nothing was changed.' -ForegroundColor Green
    }
    else {
        Write-Host "Installed AI Copilot for Revit 2027 $version in $AddinsDir." -ForegroundColor Green
    }
    if ($revit.Count -gt 0) {
        Write-Host 'Revit is running: restart Revit to load it (Revit loads add-ins only when it starts).' -ForegroundColor Yellow
    }
    Write-Host 'Next: start Revit 2027. Revit asks whether to load "AI Copilot" (the add-in is not digitally signed):'
    Write-Host 'choose "Always Load". The ribbon tab "AI Copilot" shows and hides the chat panel (docked on the right).'
    Write-Host "MCP server for your own Claude Desktop / Claude Code / Codex / Gemini: $(Join-Path $targetFolder 'bridge\RevitCopilotMcp.exe')"
}
finally {
    if ($extracted -and (Test-Path -LiteralPath $extracted)) {
        try { [System.IO.Directory]::Delete($extracted, $true) } catch { Write-Warning "Could not remove the temporary folder $extracted." }
    }
}
