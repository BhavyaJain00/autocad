<#
.SYNOPSIS
    Builds AI Copilot for Revit 2027 in Release and assembles the add-in package dist\RevitCopilot\.

.DESCRIPTION
    1. Builds src\RevitCopilot.Plugin into artifacts\build\ (dotnet --artifacts-path: bin\<project>\<config>). That
       build also builds RevitCopilot.Core and the MCP bridge (RevitCopilot.McpBridge) and copies the bridge into the
       add-in's bridge\ output folder. Its own artifacts folder keeps an open IDE's design-time builds (and the
       development builds in artifacts\dev) from disturbing it.
    2. With -Test, runs the three test projects (tests\RevitCopilot.Core.Tests, tests\RevitCopilot.McpBridge.Tests,
       tests\RevitCopilot.Plugin.Ui.Tests) into the same artifacts folder, one after the other. The UI tests render the
       panel off-screen only (no window is shown).
    3. Assembles the package:
         dist\RevitCopilot\RevitCopilot.addin               the Revit add-in manifest (from deploy\RevitCopilot.addin)
         dist\RevitCopilot\RevitCopilot\                    RevitCopilot.Plugin.dll, RevitCopilot.Core.dll, the voice
                                                            dependencies (System.Speech, WinRT.Runtime,
                                                            Microsoft.Windows.SDK.NET) ...
         dist\RevitCopilot\RevitCopilot\bridge\             RevitCopilotMcp.exe + its dependencies
       Autodesk assemblies are never copied (they are referenced with Private=false; any RevitAPI*, AdWindows,
       UIFramework* file or file whose company is Autodesk is skipped as well). XML API docs are not shipped.
    4. Checks the package: manifest (AddInId, FullClassName, Assembly path that exists), add-in, Core, voice and bridge
       files present, no Autodesk assembly, and RevitCopilotMcp.exe answers --version.
    5. With -Zip, also writes dist\RevitCopilot-<version>.zip (RevitCopilot.addin and RevitCopilot\ at its root;
       install.ps1 -Source accepts it).

    Every dotnet build/test runs under the shared build lock <repo>\.build.lock, the same lock scripts\dev-build.ps1
    uses (one build at a time on this PC; a lock older than 12 minutes is treated as stale). Builds use -m:1
    -nodeReuse:false and no shared compiler server, and the script ends with 'dotnet build-server shutdown', so no build
    process is left running.

    Works in Windows PowerShell 5.1 and PowerShell 7. Opens no windows. Never starts or touches Revit.

.PARAMETER Configuration
    Build configuration (default Release).

.PARAMETER RevitInstallDir
    Revit 2027 folder with RevitAPI.dll, RevitAPIUI.dll and AdWindows.dll
    (default: RevitInstallDir from Directory.Build.props, C:\Program Files\Autodesk\Revit 2027\).

.PARAMETER Test
    Also run the three test projects before packaging.

.PARAMETER Zip
    Also write dist\RevitCopilot-<version>.zip.

.PARAMETER NoLock
    Do not use the build lock (only when nothing else builds on this PC).

.PARAMETER LockTimeoutMinutes
    How long to wait for the build lock before giving up (default 60).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build.ps1
    powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Test -Zip
#>
[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $RevitInstallDir = '',
    [switch] $Test,
    [switch] $Zip,
    [switch] $NoLock,
    [ValidateRange(1, 600)]
    [int] $LockTimeoutMinutes = 60
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$pluginProject = Join-Path $repo 'src\RevitCopilot.Plugin\RevitCopilot.Plugin.csproj'
$manifestSource = Join-Path $repo 'deploy\RevitCopilot.addin'
$testProjects = @(
    'tests\RevitCopilot.Core.Tests\RevitCopilot.Core.Tests.csproj',
    'tests\RevitCopilot.McpBridge.Tests\RevitCopilot.McpBridge.Tests.csproj',
    'tests\RevitCopilot.Plugin.Ui.Tests\RevitCopilot.Plugin.Ui.Tests.csproj'
)
$artifacts = Join-Path $repo 'artifacts\build'
# dotnet --artifacts-path layout: bin\<project>\<configuration in lower case> for single-target projects.
$pivot = $Configuration.ToLowerInvariant()
$pluginOut = Join-Path $artifacts "bin\RevitCopilot.Plugin\$pivot"
$bridgeOut = Join-Path $artifacts "bin\RevitCopilot.McpBridge\$pivot"
$dist = Join-Path $repo 'dist'
$package = Join-Path $dist 'RevitCopilot'
$addinFolder = Join-Path $package 'RevitCopilot'
$addinBridge = Join-Path $addinFolder 'bridge'
$lockPath = Join-Path $repo '.build.lock'
$script:lockHeld = $false

function Write-Step([string] $text) { Write-Host "==> $text" -ForegroundColor Cyan }

# Runs a console program and returns its exit code and stdout lines (stderr discarded). Windows PowerShell 5.1 turns
# redirected stderr into errors, so the error preference is relaxed while it runs.
function Invoke-Native([string] $exe, [string[]] $arguments) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = @(& $exe @arguments 2>$null)
        return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
    }
    finally {
        $ErrorActionPreference = $previous
    }
}

function Find-Dotnet {
    $candidates = @()
    if ($env:DOTNET_EXE) { $candidates += $env:DOTNET_EXE }
    $candidates += (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe')
    $candidates += (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe')
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            $sdks = (Invoke-Native $candidate @('--list-sdks')).Output
            if ($sdks | Where-Object { $_ -match '^10\.' }) { return $candidate }
        }
    }
    throw 'No .NET 10 SDK found (looked at DOTNET_EXE, %LOCALAPPDATA%\Microsoft\dotnet and Program Files\dotnet). Install it or set DOTNET_EXE.'
}

function Enter-BuildLock {
    if ($NoLock) { return }
    $deadline = (Get-Date).AddMinutes($LockTimeoutMinutes)
    $announced = $false
    while ($true) {
        try {
            New-Item -ItemType File -Path $lockPath -ErrorAction Stop | Out-Null
            $script:lockHeld = $true
            return
        }
        catch {
            $existing = Get-Item -LiteralPath $lockPath -ErrorAction SilentlyContinue
            if ($existing -and ((Get-Date) - $existing.LastWriteTime).TotalMinutes -gt 12) {
                Write-Warning "Removing a stale build lock from $($existing.LastWriteTime)."
                Remove-Item -LiteralPath $lockPath -Force -ErrorAction SilentlyContinue
                continue
            }
            if (-not $existing -and -not (Test-Path -LiteralPath (Split-Path $lockPath -Parent))) { throw }
            if ((Get-Date) -gt $deadline) { throw "Timed out after $LockTimeoutMinutes min waiting for the build lock $lockPath (another build is running)." }
            if (-not $announced) { Write-Host "    waiting for the build lock ($lockPath)..."; $announced = $true }
            Start-Sleep -Seconds 15
        }
    }
}

function Exit-BuildLock {
    if ($script:lockHeld) {
        Remove-Item -LiteralPath $lockPath -Force -ErrorAction SilentlyContinue
        $script:lockHeld = $false
    }
}

# Runs one dotnet command under the build lock, its output shown on the console; returns its exit code.
function Invoke-Dotnet([string[]] $arguments) {
    Enter-BuildLock
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $script:dotnet @arguments | Out-Host
        return $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
        Exit-BuildLock
    }
}

# True for Autodesk assemblies, which must never be shipped (Revit provides them).
function Test-AutodeskFile([System.IO.FileInfo] $file) {
    if ($file.Extension -notin @('.dll', '.exe')) { return $false }
    if ($file.Name -like 'RevitAPI*.dll' -or $file.Name -like 'UIFramework*.dll' -or $file.Name -like 'Autodesk.*.dll') { return $true }
    if ($file.Name -in @('AdWindows.dll', 'AdskRevitInterop.dll', 'RevitNET.dll')) { return $true }
    $company = $file.VersionInfo.CompanyName
    return [bool]($company -and $company -match 'Autodesk')
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$script:dotnet = Find-Dotnet
Write-Step "Using $script:dotnet"

if (-not (Test-Path -LiteralPath $pluginProject)) { throw "Add-in project not found: $pluginProject" }
if (-not (Test-Path -LiteralPath $manifestSource)) { throw "Add-in manifest not found: $manifestSource" }

$commonArgs = @('-c', $Configuration, '-m:1', '-nodeReuse:false', '-p:UseSharedCompilation=false', '-v:minimal', '-clp:NoSummary', '--artifacts-path', $artifacts)
if ($RevitInstallDir) {
    if (-not $RevitInstallDir.EndsWith('\')) { $RevitInstallDir += '\' }
    $commonArgs += "-p:RevitInstallDir=$RevitInstallDir"
    $revitDir = $RevitInstallDir
}
else {
    $revitDir = 'C:\Program Files\Autodesk\Revit 2027\'
}
foreach ($reference in @('RevitAPI.dll', 'RevitAPIUI.dll', 'AdWindows.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $revitDir $reference))) {
        throw "$reference not found in '$revitDir'. Pass -RevitInstallDir <Revit 2027 folder>."
    }
}

try {
    Write-Step "Building the add-in, Core and the MCP bridge ($Configuration) into $artifacts"
    $exit = Invoke-Dotnet (@('build', $pluginProject) + $commonArgs)
    if ($exit -ne 0) {
        # A stale incremental state (for example WPF's generated *.g.cs files missing from obj\) fails the build even
        # though the sources are fine; one full rebuild clears it. Real compile errors fail again.
        Write-Warning "Build failed (exit $exit); retrying once as a full rebuild (--no-incremental)."
        $exit = Invoke-Dotnet (@('build', $pluginProject, '--no-incremental') + $commonArgs)
        if ($exit -ne 0) { throw "Build failed (exit $exit)." }
    }

    if ($Test) {
        $failed = @()
        foreach ($relative in $testProjects) {
            $testProject = Join-Path $repo $relative
            $name = [System.IO.Path]::GetFileNameWithoutExtension($testProject)
            if (-not (Test-Path -LiteralPath $testProject)) { Write-Warning "Test project not found: $relative"; $failed += $name; continue }
            Write-Step "Testing $name"
            $exit = Invoke-Dotnet (@('test', $testProject) + $commonArgs)
            if ($exit -ne 0) { $failed += $name }
        }
        if ($failed.Count -gt 0) { throw "Tests failed: $($failed -join ', ')" }
    }
}
finally {
    # Stop compiler/MSBuild servers (ours and stale ones) while holding the lock, so no build is cut off.
    $null = Invoke-Dotnet @('build-server', 'shutdown')
}

$pluginDll = Join-Path $pluginOut 'RevitCopilot.Plugin.dll'
if (-not (Test-Path -LiteralPath $pluginDll)) {
    # Should the artifacts layout ever differ (for example a configuration-and-framework pivot), find the output.
    $found = Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin\RevitCopilot.Plugin') -Recurse -Filter 'RevitCopilot.Plugin.dll' -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -ne 'bridge' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($found) {
        $pluginOut = $found.DirectoryName
        $pluginDll = $found.FullName
    }
}
if (-not (Test-Path -LiteralPath $pluginDll)) { throw "Build output missing: $pluginDll" }

Write-Step "Assembling $package"
if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Recurse -Force }
New-Item -ItemType Directory -Path $addinBridge -Force | Out-Null

$skipped = @()
$pluginRoot = (Resolve-Path -LiteralPath $pluginOut).Path.TrimEnd('\')
foreach ($file in Get-ChildItem -LiteralPath $pluginRoot -Recurse -File) {
    $relative = $file.FullName.Substring($pluginRoot.Length).TrimStart('\')
    if ($file.Extension -eq '.xml') { continue }                       # API docs
    if (Test-AutodeskFile $file) { $skipped += $relative; continue }    # never ship Autodesk assemblies
    $target = Join-Path $addinFolder $relative
    $targetDir = Split-Path $target -Parent
    if (-not (Test-Path -LiteralPath $targetDir)) { New-Item -ItemType Directory -Path $targetDir -Force | Out-Null }
    Copy-Item -LiteralPath $file.FullName -Destination $target -Force
}
if ($skipped.Count -gt 0) { Write-Warning "Not shipped (Autodesk assemblies): $($skipped -join ', ')" }

# The add-in build copies the bridge into bridge\; fall back to the bridge's own output if that step did not run.
$bridgeExe = Join-Path $addinBridge 'RevitCopilotMcp.exe'
if (-not (Test-Path -LiteralPath $bridgeExe)) {
    if (-not (Test-Path -LiteralPath (Join-Path $bridgeOut 'RevitCopilotMcp.exe'))) {
        throw "The MCP bridge was not built: neither $bridgeExe nor $bridgeOut\RevitCopilotMcp.exe exists."
    }
    Write-Warning "bridge\ missing in the add-in output; copying it from $bridgeOut."
    Get-ChildItem -LiteralPath $bridgeOut -File | Where-Object { $_.Extension -ne '.xml' } |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $addinBridge -Force }
}

# Manifest: copied as it is (UTF-8), then checked.
$manifestTarget = Join-Path $package 'RevitCopilot.addin'
Copy-Item -LiteralPath $manifestSource -Destination $manifestTarget -Force

Write-Step 'Checking the package'
[xml] $manifest = Get-Content -LiteralPath $manifestTarget -Raw -Encoding UTF8
if ($manifest.DocumentElement.LocalName -ne 'RevitAddIns') { throw "$manifestSource is not a Revit add-in manifest (<RevitAddIns>)." }
$addins = @($manifest.SelectNodes('/RevitAddIns/AddIn'))
if ($addins.Count -ne 1) { throw "$manifestSource must hold exactly one <AddIn>." }
$addin = $addins[0]
if ($addin.GetAttribute('Type') -ne 'Application') { throw 'The manifest <AddIn> must be Type="Application".' }
$guid = [Guid]::Empty
if (-not [Guid]::TryParse([string]$addin.AddInId, [ref]$guid)) { throw "The manifest AddInId '$($addin.AddInId)' is not a GUID." }
if ([string]$addin.FullClassName -ne 'RevitCopilot.Plugin.Revit.RevitApp') { throw "Unexpected FullClassName '$($addin.FullClassName)'." }
foreach ($field in @('Name', 'VendorId')) {
    if (-not [string]$addin.$field) { throw "The manifest has no <$field>." }
}
$assemblyPath = Join-Path $package ([string]$addin.Assembly)
if (-not (Test-Path -LiteralPath $assemblyPath)) { throw "The manifest loads '$($addin.Assembly)', which is not in the package." }

$required = @(
    'RevitCopilot.Plugin.dll', 'RevitCopilot.Core.dll',
    'System.Speech.dll', 'WinRT.Runtime.dll', 'Microsoft.Windows.SDK.NET.dll',
    'bridge\RevitCopilotMcp.exe', 'bridge\RevitCopilotMcp.dll', 'bridge\RevitCopilotMcp.runtimeconfig.json',
    'bridge\RevitCopilot.Core.dll', 'bridge\ModelContextProtocol.Core.dll'
)
foreach ($file in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $addinFolder $file))) { throw "The package is missing RevitCopilot\$file" }
}

$autodesk = @(Get-ChildItem -LiteralPath $package -Recurse -File | Where-Object { Test-AutodeskFile $_ })
if ($autodesk.Count -gt 0) { throw "Autodesk assemblies must not be shipped: $($autodesk.FullName -join ', ')" }

$bridgeRun = Invoke-Native $bridgeExe @('--version')
if ($bridgeRun.ExitCode -ne 0) { throw "RevitCopilotMcp.exe --version failed (exit $($bridgeRun.ExitCode)). Is the .NET 10 runtime installed?" }
$bridgeVersion = ($bridgeRun.Output -join ' ').Trim()

$version = (Get-Item -LiteralPath $pluginDll).VersionInfo.ProductVersion
if (-not $version) { $version = '0.0.0' }
$version = ($version -split '\+')[0]

$files = @(Get-ChildItem -LiteralPath $package -Recurse -File)
$sizeMb = [Math]::Round((($files | Measure-Object Length -Sum).Sum / 1MB), 1)

if ($Zip) {
    $zipPath = Join-Path $dist "RevitCopilot-$version.zip"
    Write-Step "Writing $zipPath"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $package '*') -DestinationPath $zipPath
}

Write-Host ''
Write-Host "Package ready: $package" -ForegroundColor Green
Write-Host "  add-in   $version   (AddInId $guid)"
Write-Host "  bridge   $bridgeVersion"
Write-Host "  $($files.Count) files, $sizeMb MB"
Write-Host 'Install with: powershell -ExecutionPolicy Bypass -File scripts\install.ps1   (add -WhatIf to preview)'
