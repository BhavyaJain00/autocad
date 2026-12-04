<#
.SYNOPSIS
    Shows what the AI Copilot does in Revit, live, and analyses it afterwards.

.DESCRIPTION
    Reads the add-in's log (%LOCALAPPDATA%\RevitCopilot\logs\addin.log, or REVITCOPILOT_HOME\logs\addin.log): every
    tool the AI calls (with its result and time), the AI CLI runs (Claude Code / Codex / Gemini), approvals, problems,
    warnings and errors. -Bridge reads the MCP bridge's log (bridge.log) instead.

    Live (default): a coloured, readable stream of new lines, as the AI works. Ctrl+C stops it.
    -Report: a summary of a period: tool calls (count, failures, average and longest time), problems, grouped warnings
    and errors, and hints on what to improve.

.PARAMETER Report
    Print the analysis instead of following the log.

.PARAMETER Since
    Period for -Report: 'session' (default: since Revit last started the copilot), 'today', 'all', a number of hours
    (e.g. 2), or a date/time (e.g. "2026-12-04 13:00").

.PARAMETER Tail
    Live mode: how many earlier lines to show first (default 40).

.PARAMETER NoFollow
    Live mode: show the last -Tail lines and stop (no waiting for new ones).

.PARAMETER Save
    -Report: also write the report to this text file.

.PARAMETER Bridge
    Read bridge.log (the MCP bridge RevitCopilotMcp.exe) instead of addin.log.

.PARAMETER LogFile
    Another log file (default %LOCALAPPDATA%\RevitCopilot\logs\addin.log).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1
    powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1 -Report
    powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1 -Report -Since today -Save report.txt
    powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1 -Bridge -NoFollow -Tail 100
#>
[CmdletBinding()]
param(
    [switch] $Report,
    [switch] $NoFollow,
    [string] $Since = 'session',
    [int] $Tail = 40,
    [string] $Save = '',
    [switch] $Bridge,
    [string] $LogFile = ''
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

if (-not $LogFile) {
    $home_ = if ($env:REVITCOPILOT_HOME) { $env:REVITCOPILOT_HOME } else { Join-Path $env:LOCALAPPDATA 'RevitCopilot' }
    $name = if ($Bridge) { 'bridge.log' } else { 'addin.log' }
    $LogFile = Join-Path $home_ "logs\$name"
}
if (-not (Test-Path -LiteralPath $LogFile)) {
    Write-Host "No log yet at $LogFile (start Revit with the AI Copilot add-in once)." -ForegroundColor Yellow
    exit 1
}

$LineRx = [regex]'^(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<level>[A-Z]+)\] \[\d+\] (?<msg>.*)$'
# PluginPipeHandler: "Tool <name> (<call id>[, <chat>]) ok|failed in <ms> ms: <message>", "... rejected: ...",
# "... cancelled.", "... refused: ...".
$ToolRx = [regex]'^Tool (?<tool>\S+) \((?<ctx>[^)]*)\) (?<result>ok|failed|rejected|cancelled|refused)(?: in (?<ms>\d+) ms)?(?:: (?<summary>.*)|\.)?$'
$ProcessRx = [regex]'^Started process (?<pid>\d+): (?<exe>.*?) \((?<args>\d+) args\)$'
$StartRx = [regex]'^AI Copilot \S+ starting in '

function Get-Width {
    try { return [Math]::Max(60, $Host.UI.RawUI.WindowSize.Width - 1) } catch { return 160 }
}

function Fit([string] $text, [int] $width) {
    if ($text.Length -le $width) { return $text }
    return $text.Substring(0, [Math]::Max(0, $width - 3)) + '...'
}

function Sec([double] $ms) { return ('{0,6:0.0}s' -f ($ms / 1000.0)) }

# One log line -> @{ Color; Text } for the live view.
function Format-Line([string] $line) {
    $m = $LineRx.Match($line)
    if (-not $m.Success) { return @{ Color = 'DarkGray'; Text = '      ' + $line.Trim() } }
    $clock = $m.Groups['time'].Value.Substring(11, 8)
    $level = $m.Groups['level'].Value
    $msg = $m.Groups['msg'].Value

    $t = $ToolRx.Match($msg)
    if ($t.Success) {
        $result = $t.Groups['result'].Value
        $summary = $t.Groups['summary'].Value
        $color = 'Green'
        if ($result -eq 'failed') { $color = 'Red' }
        elseif ($result -ne 'ok') { $color = 'Yellow' }
        $time = '       '
        if ($t.Groups['ms'].Success) { $time = Sec ([double]$t.Groups['ms'].Value) }
        $flag = ''
        if ($result -ne 'ok') { $flag = $result.ToUpper() + ' ' }
        return @{ Color = $color; Text = ('{0} TOOL  {1,-22} {2}  {3}{4}' -f $clock, $t.Groups['tool'].Value, $time, $flag, $summary) }
    }

    $p = $ProcessRx.Match($msg)
    if ($p.Success) {
        $who = 'node CLI (ChatGPT/Gemini)'
        if ($p.Groups['exe'].Value -match 'claude') { $who = 'Claude Code' }
        elseif ($p.Groups['exe'].Value -match 'codex') { $who = 'Codex (ChatGPT)' }
        elseif ($p.Groups['exe'].Value -match 'gemini') { $who = 'Gemini CLI' }
        return @{ Color = 'Magenta'; Text = ('{0} AI    {1} started (process {2})' -f $clock, $who, $p.Groups['pid'].Value) }
    }
    if ($msg -match '^Terminated job of process (\d+)') {
        return @{ Color = 'DarkMagenta'; Text = ('{0} AI    finished (process {1})' -f $clock, $Matches[1]) }
    }
    if ($StartRx.IsMatch($msg)) {
        return @{ Color = 'White'; Text = ('{0} ===== {1} =====' -f $clock, $msg) }
    }
    if ($level -eq 'ERROR') { return @{ Color = 'Red'; Text = ('{0} ERROR {1}' -f $clock, $msg) } }
    if ($level -eq 'WARN') { return @{ Color = 'Yellow'; Text = ('{0} WARN  {1}' -f $clock, $msg) } }
    if ($msg -match '^Approval ' -or $msg -match '\] Approval ') { return @{ Color = 'Cyan'; Text = ('{0}       {1}' -f $clock, $msg) } }
    if ($msg -match '^\[\S+ \S+\] ') { return @{ Color = 'DarkGray'; Text = ('{0}       {1}' -f $clock, $msg) } }
    return @{ Color = 'Gray'; Text = ('{0}       {1}' -f $clock, $msg) }
}

# ---------------------------------------------------------------------------------------------------- live

if (-not $Report) {
    try { $Host.UI.RawUI.WindowTitle = 'AI Copilot for Revit - live log' } catch { }
    Write-Host "AI Copilot live log: $LogFile" -ForegroundColor White
    Write-Host 'TOOL = a tool the AI called (result, time, message); AI = a CLI run; grey [tool id] lines = details of a call. Ctrl+C stops.' -ForegroundColor DarkGray
    Write-Host ''
    $show = {
        $f = Format-Line $_
        Write-Host (Fit $f.Text (Get-Width)) -ForegroundColor $f.Color
    }
    if ($NoFollow) {
        Get-Content -LiteralPath $LogFile -Tail $Tail -Encoding UTF8 | ForEach-Object $show
    }
    else {
        Get-Content -LiteralPath $LogFile -Tail $Tail -Wait -Encoding UTF8 | ForEach-Object $show
    }
    return
}

# ---------------------------------------------------------------------------------------------------- report

$lines = @(Get-Content -LiteralPath $LogFile -Encoding UTF8)
$entries = New-Object System.Collections.Generic.List[object]
foreach ($line in $lines) {
    $m = $LineRx.Match($line)
    if ($m.Success) {
        $entries.Add([pscustomobject]@{
            Time  = [datetime]::ParseExact($m.Groups['time'].Value, 'yyyy-MM-dd HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture)
            Level = $m.Groups['level'].Value
            Msg   = $m.Groups['msg'].Value
        })
    }
}
if ($entries.Count -eq 0) { Write-Host 'The log has no entries.' -ForegroundColor Yellow; exit 1 }

$from = [datetime]::MinValue
switch -Regex ($Since) {
    '^session$' {
        $start = $entries | Where-Object { $StartRx.IsMatch($_.Msg) } | Select-Object -Last 1
        if ($start) { $from = $start.Time }
    }
    '^today$' { $from = (Get-Date).Date }
    '^all$' { $from = [datetime]::MinValue }
    '^\d+(\.\d+)?$' { $from = (Get-Date).AddHours(-[double]$Since) }
    default { $from = [datetime]::Parse($Since, [Globalization.CultureInfo]::CurrentCulture) }
}
$period = @($entries | Where-Object { $_.Time -ge $from })

$tools = @{}
$problems = New-Object System.Collections.Generic.List[object]
$issues = @{}
$aiRuns = 0
$approvals = 0

foreach ($en in $period) {
    $msg = $en.Msg
    $t = $ToolRx.Match($msg)
    if ($t.Success) {
        $name = $t.Groups['tool'].Value
        if (-not $tools.ContainsKey($name)) { $tools[$name] = [pscustomobject]@{ Name = $name; Calls = 0; Failed = 0; Other = 0; TotalMs = 0.0; MaxMs = 0.0 } }
        $row = $tools[$name]
        $row.Calls++
        $result = $t.Groups['result'].Value
        if ($result -eq 'failed') { $row.Failed++ }
        elseif ($result -ne 'ok') { $row.Other++ }
        if ($t.Groups['ms'].Success) {
            $ms = [double]$t.Groups['ms'].Value
            $row.TotalMs += $ms
            if ($ms -gt $row.MaxMs) { $row.MaxMs = $ms }
        }
        if ($result -ne 'ok') {
            $problems.Add([pscustomobject]@{ Time = $en.Time; Text = "$name ${result}: $($t.Groups['summary'].Value)" })
        }
        continue
    }
    if ($ProcessRx.IsMatch($msg)) { $aiRuns++; continue }
    if ($msg -match 'Approval ') { $approvals++ }
    if ($en.Level -eq 'WARN' -or $en.Level -eq 'ERROR') {
        $key = $en.Level + ' ' + (($msg -replace '\d+', 'N') -replace "'[^']*'", "'..'")
        if ($key.Length -gt 140) { $key = $key.Substring(0, 140) }
        if ($issues.ContainsKey($key)) { $issues[$key]++ } else { $issues[$key] = 1 }
    }
}

$out = New-Object System.Text.StringBuilder
function Say([string] $text, [string] $color = 'Gray') {
    Write-Host $text -ForegroundColor $color
    [void]$out.AppendLine($text)
}

$periodText = if ($from -eq [datetime]::MinValue) { 'whole log' } else { 'since ' + $from.ToString('yyyy-MM-dd HH:mm') }
Say "AI Copilot for Revit log report ($periodText)" 'White'
Say "Log: $LogFile" 'DarkGray'
Say ''

$toolCalls = ($tools.Values | Measure-Object -Property Calls -Sum).Sum
if (-not $toolCalls) { $toolCalls = 0 }
$failedCalls = ($tools.Values | Measure-Object -Property Failed -Sum).Sum
if (-not $failedCalls) { $failedCalls = 0 }
$toolMs = ($tools.Values | Measure-Object -Property TotalMs -Sum).Sum
if (-not $toolMs) { $toolMs = 0 }
Say 'SUMMARY' 'Cyan'
Say ('  AI runs (CLI starts)     {0}' -f $aiRuns)
Say ('  Tool calls               {0}  ({1} failed)' -f $toolCalls, $failedCalls)
Say ('  Time in tools            {0:0.0} min' -f ($toolMs / 60000.0))
Say ('  Approval lines           {0}' -f $approvals)
Say ''

if ($tools.Count -gt 0) {
    Say 'TOOLS (by total time)' 'Cyan'
    Say ('  {0,-26} {1,6} {2,7} {3,9} {4,9} {5,10}' -f 'tool', 'calls', 'failed', 'avg', 'max', 'total')
    foreach ($row in ($tools.Values | Sort-Object TotalMs -Descending)) {
        $avg = 0.0
        if ($row.Calls -gt 0) { $avg = $row.TotalMs / $row.Calls }
        $color = 'Gray'
        if ($row.Failed -gt 0) { $color = 'Yellow' }
        Say ('  {0,-26} {1,6} {2,7} {3,8:0.0}s {4,8:0.0}s {5,8:0.0}min' -f $row.Name, $row.Calls, ($row.Failed + $row.Other), ($avg / 1000), ($row.MaxMs / 1000), ($row.TotalMs / 60000)) $color
    }
    Say ''
}

if ($problems.Count -gt 0) {
    $shown = [Math]::Min(15, $problems.Count)
    Say ("PROBLEMS (latest {0} of {1})" -f $shown, $problems.Count) 'Cyan'
    foreach ($pr in ($problems | Select-Object -Last 15)) { Say ('  {0}  {1}' -f $pr.Time.ToString('HH:mm:ss'), (Fit $pr.Text 220)) 'Yellow' }
    Say ''
}

if ($issues.Count -gt 0) {
    Say 'WARNINGS AND ERRORS (grouped)' 'Cyan'
    foreach ($kv in ($issues.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 10)) {
        $color = 'Yellow'
        if ($kv.Key.StartsWith('ERROR')) { $color = 'Red' }
        Say ('  {0,4}x  {1}' -f $kv.Value, $kv.Key) $color
    }
    Say ''
}

Say 'HINTS' 'Cyan'
$hints = 0
if ($toolCalls -gt 0 -and ($failedCalls / $toolCalls) -gt 0.1) {
    Say ("  - {0:0}% of tool calls failed: the AI is retrying a lot (wasted time and tokens). See PROBLEMS for the messages." -f (100.0 * $failedCalls / $toolCalls)) 'White'; $hints++
}
if ($tools.ContainsKey('capture_view') -and $toolCalls -gt 0 -and ($tools['capture_view'].Calls / $toolCalls) -gt 0.3) {
    Say '  - Many pictures (capture_view): numeric checks (check_model, list_elements) are faster and more exact.' 'White'; $hints++
}
if ($tools.ContainsKey('undo') -and $tools['undo'].Calls -gt 5) {
    Say ("  - {0} undo calls: stages are being redone often. Check the PROBLEMS and the instructions for that stage." -f $tools['undo'].Calls) 'White'; $hints++
}
$slow = @($tools.Values | Where-Object { $_.Calls -gt 0 -and ($_.TotalMs / $_.Calls) -gt 20000 })
foreach ($row in $slow) {
    Say ("  - {0} takes {1:0} s on average (Watch mode pauses after each element; Fast mode skips them)." -f $row.Name, ($row.TotalMs / $row.Calls / 1000)) 'White'; $hints++
}
if ($hints -eq 0) { Say '  - Nothing stands out in this period.' 'White' }

if ($Save) {
    $target = $Save
    if (-not [System.IO.Path]::IsPathRooted($target)) { $target = Join-Path (Get-Location) $target }
    [System.IO.File]::WriteAllText($target, $out.ToString(), [System.Text.Encoding]::UTF8)
    Write-Host ''
    Write-Host "Saved: $target" -ForegroundColor DarkGray
}
