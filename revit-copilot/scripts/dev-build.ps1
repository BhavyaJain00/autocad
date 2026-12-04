<#
.SYNOPSIS
    Development build of the Revit copilot (one build at a time on this PC), printing only the unique errors.

.DESCRIPTION
    Waits for the build lock <repo>\.build.lock (created exclusively; older than 12 minutes = stale), builds the given
    project (default: the add-in, which also builds Core and the MCP bridge) in Release into artifacts\dev, releases the
    lock, and prints "BUILD OK" or the unique compiler errors (file(line,col): error CODE: text). Never starts Revit.
    Works in Windows PowerShell 5.1.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1
    powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1 -Project tests\RevitCopilot.Core.Tests\RevitCopilot.Core.Tests.csproj
    powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1 -Test tests\RevitCopilot.Core.Tests\RevitCopilot.Core.Tests.csproj -Filter "FullyQualifiedName~Plan"
#>
[CmdletBinding()]
param(
    [string] $Project = 'src\RevitCopilot.Plugin\RevitCopilot.Plugin.csproj',
    [string] $Test = '',
    [string] $Filter = '',
    [int] $LockTimeoutMinutes = 40
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$lockPath = Join-Path $repo '.build.lock'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$deadline = (Get-Date).AddMinutes($LockTimeoutMinutes)
$held = $false
$announced = $false
while (-not $held) {
    try {
        New-Item -ItemType File -Path $lockPath -ErrorAction Stop | Out-Null
        $held = $true
    }
    catch {
        $existing = Get-Item -LiteralPath $lockPath -ErrorAction SilentlyContinue
        if ($existing -and $existing.LastWriteTime -lt (Get-Date).AddMinutes(-12)) {
            Remove-Item -LiteralPath $lockPath -Force -ErrorAction SilentlyContinue
            continue
        }
        if ((Get-Date) -gt $deadline) { Write-Output "LOCK TIMEOUT: another build holds $lockPath"; exit 2 }
        if (-not $announced) { Write-Output "waiting for the build lock..."; $announced = $true }
        Start-Sleep -Seconds 5
    }
}

$log = Join-Path $env:TEMP ("revitcopilot-build-" + [Guid]::NewGuid().ToString('N') + '.txt')
try {
    Push-Location $repo
    $common = @('-c', 'Release', '--artifacts-path', 'artifacts\dev', '-m:1', '-nodeReuse:false', '-p:UseSharedCompilation=false', '-v:q', '-clp:NoSummary')
    if ($Test) {
        $arguments = @('test', $Test) + $common
        if ($Filter) { $arguments += @('--filter', $Filter) }
    }
    else {
        $arguments = @('build', $Project) + $common
    }
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & $dotnet @arguments *> $log
    $code = $LASTEXITCODE
    $ErrorActionPreference = $previous
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $lockPath -Force -ErrorAction SilentlyContinue
}

$lines = Get-Content -LiteralPath $log -ErrorAction SilentlyContinue
$errors = @($lines | Where-Object { $_ -match ': error ' } | ForEach-Object {
        ($_ -replace '^.*?\\(src|tests)\\', '$1\') -replace ' \[[A-Z]:\\.*$', ''
    } | Select-Object -Unique)
if ($Test) {
    $lines | Where-Object { $_ -match 'Passed!|Failed!|Failed |error|Total tests|\[FAIL\]' } | Select-Object -First 80 | ForEach-Object { Write-Output $_ }
}
if ($code -eq 0 -and $errors.Count -eq 0) {
    Write-Output 'BUILD OK'
}
else {
    $errors | Select-Object -First 100 | ForEach-Object { Write-Output $_ }
    Write-Output ("BUILD FAILED (exit $code, $($errors.Count) unique errors). Full log: $log")
    exit 1
}
Remove-Item -LiteralPath $log -Force -ErrorAction SilentlyContinue
