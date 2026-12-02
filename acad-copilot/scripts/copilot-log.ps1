<#
.SYNOPSIS
    Shows what the AI Copilot does in AutoCAD, live, and analyses it afterwards.

.DESCRIPTION
    Reads the add-in's log (%LOCALAPPDATA%\AcadCopilot\logs\addin.log): every tool the AI calls, every drawing stage
    (run_commands) with each AutoCAD command typed, timings, problems, warnings and errors.

    Live (default): a coloured, readable stream of new lines, as the AI works. Ctrl+C stops it.
    -Report: a summary of a period: tool calls, typing speed (seconds per command), slowest stages and commands,
    how the waits for AutoCAD ended (WAITS: prompt seen, command ended, quiet, fallback timers...), problems, warnings,
    and hints on what to improve.

.PARAMETER Report
    Print the analysis instead of following the log.

.PARAMETER Since
    Period for -Report: 'session' (default: since AutoCAD last started the copilot), 'today', 'all', a number of hours
    (e.g. 2), or a date/time (e.g. "2026-12-02 13:00").

.PARAMETER Tail
    Live mode: how many earlier lines to show first (default 40).

.PARAMETER NoFollow
    Live mode: show the last -Tail lines and stop (no waiting for new ones).

.PARAMETER Save
    -Report: also write the report to this text file.

.PARAMETER LogFile
    Another log file (default %LOCALAPPDATA%\AcadCopilot\logs\addin.log).

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1
    powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1 -Report
    powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1 -Report -Since today -Save report.txt
#>
[CmdletBinding()]
param(
    [switch] $Report,
    [switch] $NoFollow,
    [string] $Since = 'session',
    [int] $Tail = 40,
    [string] $Save = '',
    [string] $LogFile = ''
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

if (-not $LogFile) { $LogFile = Join-Path $env:LOCALAPPDATA 'AcadCopilot\logs\addin.log' }
if (-not (Test-Path -LiteralPath $LogFile)) {
    Write-Host "No log yet at $LogFile (start AutoCAD with the AI Copilot once)." -ForegroundColor Yellow
    exit 1
}

$LineRx = [regex]'^(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<level>[A-Z]+)\] \[\d+\] (?<msg>.*)$'
$ToolRx = [regex]'^Tool (?<tool>\S+) \((?<ctx>[^)]*)\) (?<result>ok|failed|rejected)(?: in (?<ms>\d+) ms)?: (?<summary>.*)$'
$StageStartRx = [regex]"^run_commands '(?<title>.*)': (?<n>\d+) steps, (?<mode>\w+) mode\.$"
$StageEndRx = [regex]"^run_commands '(?<title>.*)': (?<outcome>Completed|Stopped|Cancelled|Failed), (?<run>\d+)/(?<total>\d+) steps, (?<c>\d+) created, (?<m>\d+) modified, (?<e>\d+) erased in (?<ms>\d+) ms"
$StepRx = [regex]"^run_commands '(?<title>.*)' step (?<i>\d+)/(?<n>\d+) (?<body>.*): (?<status>Finished|LeftWaiting|Cancelled|Failed|NotRun|Completed) in (?<ms>\d+) ms(?<rest>.*)$"
$WaitsRx = [regex]"^run_commands '(?<title>.*)' waits: (?<n>\d+) in (?<wms>\d+) ms of (?<ms>\d+) ms total(?:; (?<paths>.*?))?\.$"
$PathRx = [regex]'(?<name>[a-z0-9-]+) (?<count>\d+) avg (?<avg>\d+) ms'
$ProcessRx = [regex]'^Started process (?<pid>\d+): (?<exe>.*?) \((?<args>\d+) args\)$'
$StartRx = [regex]'^AI Copilot \S+ starting in AutoCAD'

# Wait exits that end on a fallback timer (the engine could not see AutoCAD take the input).
$FallbackExits = @('fallback-2s', 'settle-3s')

# "prompt-event 2 avg 45 ms, ended 1 avg 80 ms" -> objects with Name, Count, Ms (total, from the average).
function Get-WaitPaths([string] $text) {
    $list = New-Object System.Collections.Generic.List[object]
    foreach ($m in $PathRx.Matches($text)) {
        $count = [int]$m.Groups['count'].Value
        $list.Add([pscustomobject]@{ Name = $m.Groups['name'].Value; Count = $count; Ms = [double]$count * [double]$m.Groups['avg'].Value })
    }
    return , $list
}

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
        elseif ($result -eq 'rejected' -or $summary -match 'PROBLEMS') { $color = 'Yellow' }
        $time = '       '
        if ($t.Groups['ms'].Success) { $time = Sec ([double]$t.Groups['ms'].Value) }
        $flag = ''
        if ($result -ne 'ok') { $flag = $result.ToUpper() + ' ' }
        return @{ Color = $color; Text = ('{0} TOOL  {1,-20} {2}  {3}{4}' -f $clock, $t.Groups['tool'].Value, $time, $flag, $summary) }
    }

    $s = $StepRx.Match($msg)
    if ($s.Success) {
        $status = $s.Groups['status'].Value
        $color = 'DarkGreen'
        if ($status -eq 'Failed') { $color = 'Red' } elseif ($status -ne 'Finished' -and $status -ne 'Completed') { $color = 'Yellow' }
        $tail = ''
        if ($status -ne 'Finished') { $tail = "  [$status$($s.Groups['rest'].Value.TrimEnd('.'))]" }
        elseif ($s.Groups['rest'].Value.Trim('.').Length -gt 0) { $tail = "  [$($s.Groups['rest'].Value.Trim(' ', ',', ';', '.'))]" }
        if ($color -eq 'DarkGreen' -and $s.Groups['rest'].Value -match 'fallback-2s|settle-3s') { $color = 'DarkYellow' }
        return @{ Color = $color; Text = ('{0}         {1,5} {2}  {3}{4}' -f $clock, ($s.Groups['i'].Value + '/' + $s.Groups['n'].Value), (Sec ([double]$s.Groups['ms'].Value)), $s.Groups['body'].Value, $tail) }
    }

    $w = $WaitsRx.Match($msg)
    if ($w.Success) {
        $n = [int]$w.Groups['n'].Value
        $wms = [double]$w.Groups['wms'].Value
        $fallbackMs = 0.0
        foreach ($p in (Get-WaitPaths $w.Groups['paths'].Value)) { if ($FallbackExits -contains $p.Name) { $fallbackMs += $p.Ms } }
        $color = 'DarkCyan'
        if ($wms -gt 0 -and ($fallbackMs / $wms) -gt 0.3) { $color = 'Yellow' }
        $avg = 0.0
        if ($n -gt 0) { $avg = $wms / $n }
        return @{ Color = $color; Text = ('{0} WAITS   {1} waits, {2} of {3} waiting (avg {4:0} ms): {5}' -f $clock, $n, (Sec $wms).Trim(), (Sec ([double]$w.Groups['ms'].Value)).Trim(), $avg, $w.Groups['paths'].Value) }
    }

    $a = $StageStartRx.Match($msg)
    if ($a.Success) {
        return @{ Color = 'Cyan'; Text = ('{0} STAGE > {1}  ({2} commands, {3} mode)' -f $clock, $a.Groups['title'].Value, $a.Groups['n'].Value, $a.Groups['mode'].Value) }
    }

    $e = $StageEndRx.Match($msg)
    if ($e.Success) {
        $run = [int]$e.Groups['run'].Value
        $ms = [double]$e.Groups['ms'].Value
        $per = ''
        if ($run -gt 0) { $per = ' ({0:0.0}s per command)' -f ($ms / 1000.0 / $run) }
        $color = 'Cyan'
        if ($e.Groups['outcome'].Value -ne 'Completed') { $color = 'Yellow' }
        return @{ Color = $color; Text = ('{0} STAGE = {1}: {2} {3}/{4}  +{5} created ~{6} modified -{7} erased  {8}{9}' -f $clock, $e.Groups['title'].Value, $e.Groups['outcome'].Value, $run, $e.Groups['total'].Value, $e.Groups['c'].Value, $e.Groups['m'].Value, $e.Groups['e'].Value, (Sec $ms).Trim(), $per) }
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
    if ($msg -match '^Checkpoint ') { return @{ Color = 'DarkGray'; Text = ('{0}       {1}' -f $clock, $msg) } }
    return @{ Color = 'Gray'; Text = ('{0}       {1}' -f $clock, $msg) }
}

# ---------------------------------------------------------------------------------------------------- live

if (-not $Report) {
    try { $Host.UI.RawUI.WindowTitle = 'AI Copilot - live log' } catch { }
    Write-Host "AI Copilot live log: $LogFile" -ForegroundColor White
    Write-Host 'TOOL = a tool the AI called; STAGE = a drawing stage (run_commands) and its typed commands; WAITS = how its waits for AutoCAD ended; AI = a CLI run. Ctrl+C stops.' -ForegroundColor DarkGray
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
$stages = New-Object System.Collections.Generic.List[object]
$steps = New-Object System.Collections.Generic.List[object]
$problems = New-Object System.Collections.Generic.List[object]
$issues = @{}
$aiRuns = 0
$waitPaths = @{}
$waitStages = 0
$waitCount = 0
$waitMs = 0.0
$waitStageMs = 0.0

foreach ($en in $period) {
    $msg = $en.Msg
    $t = $ToolRx.Match($msg)
    if ($t.Success) {
        $name = $t.Groups['tool'].Value
        if (-not $tools.ContainsKey($name)) { $tools[$name] = [pscustomobject]@{ Name = $name; Calls = 0; Failed = 0; Rejected = 0; TotalMs = 0.0; MaxMs = 0.0 } }
        $row = $tools[$name]
        $row.Calls++
        $result = $t.Groups['result'].Value
        if ($result -eq 'failed') { $row.Failed++ }
        if ($result -eq 'rejected') { $row.Rejected++ }
        if ($t.Groups['ms'].Success) {
            $ms = [double]$t.Groups['ms'].Value
            $row.TotalMs += $ms
            if ($ms -gt $row.MaxMs) { $row.MaxMs = $ms }
        }
        $summary = $t.Groups['summary'].Value
        if ($result -ne 'ok' -or $summary -match 'PROBLEMS') {
            $problems.Add([pscustomobject]@{ Time = $en.Time; Text = "$name ${result}: $summary" })
        }
        continue
    }
    $e = $StageEndRx.Match($msg)
    if ($e.Success) {
        $stages.Add([pscustomobject]@{
            Time = $en.Time; Title = $e.Groups['title'].Value; Outcome = $e.Groups['outcome'].Value
            Run = [int]$e.Groups['run'].Value; Total = [int]$e.Groups['total'].Value
            Created = [int]$e.Groups['c'].Value; Ms = [double]$e.Groups['ms'].Value
        })
        continue
    }
    $s = $StepRx.Match($msg)
    if ($s.Success) {
        $cmd = ($s.Groups['body'].Value -split ' ')[0].ToUpperInvariant()
        $steps.Add([pscustomobject]@{ Command = $cmd; Ms = [double]$s.Groups['ms'].Value; Status = $s.Groups['status'].Value })
        if ($s.Groups['status'].Value -ne 'Finished') {
            $problems.Add([pscustomobject]@{ Time = $en.Time; Text = "step $($s.Groups['i'].Value)/$($s.Groups['n'].Value) of '$($s.Groups['title'].Value)': $($s.Groups['body'].Value) -> $($s.Groups['status'].Value)$($s.Groups['rest'].Value)" })
        }
        continue
    }
    $w = $WaitsRx.Match($msg)
    if ($w.Success) {
        $waitStages++
        $waitCount += [int]$w.Groups['n'].Value
        $waitMs += [double]$w.Groups['wms'].Value
        $waitStageMs += [double]$w.Groups['ms'].Value
        foreach ($p in (Get-WaitPaths $w.Groups['paths'].Value)) {
            if (-not $waitPaths.ContainsKey($p.Name)) { $waitPaths[$p.Name] = [pscustomobject]@{ Name = $p.Name; Count = 0; Ms = 0.0 } }
            $waitPaths[$p.Name].Count += $p.Count
            $waitPaths[$p.Name].Ms += $p.Ms
        }
        continue
    }
    if ($ProcessRx.IsMatch($msg)) { $aiRuns++; continue }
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
Say "AI Copilot log report ($periodText)" 'White'
Say "Log: $LogFile" 'DarkGray'
Say ''

$typed = ($stages | Measure-Object -Property Run -Sum).Sum
$stageMs = ($stages | Measure-Object -Property Ms -Sum).Sum
if (-not $typed) { $typed = 0 }
if (-not $stageMs) { $stageMs = 0 }
$toolCalls = ($tools.Values | Measure-Object -Property Calls -Sum).Sum
if (-not $toolCalls) { $toolCalls = 0 }
Say 'SUMMARY' 'Cyan'
Say ('  AI runs (CLI starts)     {0}' -f $aiRuns)
Say ('  Tool calls               {0}' -f $toolCalls)
Say ('  Drawing stages           {0}  ({1} completed, {2} stopped/cancelled/failed)' -f $stages.Count, @($stages | Where-Object Outcome -eq 'Completed').Count, @($stages | Where-Object Outcome -ne 'Completed').Count)
Say ('  AutoCAD commands typed   {0}' -f $typed)
Say ('  Time typing in AutoCAD   {0:0.0} min' -f ($stageMs / 60000.0))
$perCommand = 0.0
if ($typed -gt 0) { $perCommand = $stageMs / 1000.0 / $typed; Say ('  Average per command      {0:0.0} s' -f $perCommand) }
Say ''

if ($tools.Count -gt 0) {
    Say 'TOOLS (by total time)' 'Cyan'
    Say ('  {0,-24} {1,6} {2,7} {3,9} {4,9} {5,10}' -f 'tool', 'calls', 'failed', 'avg', 'max', 'total')
    foreach ($row in ($tools.Values | Sort-Object TotalMs -Descending)) {
        $avg = 0.0
        if ($row.Calls -gt 0) { $avg = $row.TotalMs / $row.Calls }
        $color = 'Gray'
        if ($row.Failed -gt 0) { $color = 'Yellow' }
        Say ('  {0,-24} {1,6} {2,7} {3,8:0.0}s {4,8:0.0}s {5,8:0.0}min' -f $row.Name, $row.Calls, ($row.Failed + $row.Rejected), ($avg / 1000), ($row.MaxMs / 1000), ($row.TotalMs / 60000)) $color
    }
    Say ''
}

if ($stages.Count -gt 0) {
    Say 'SLOWEST STAGES (seconds per typed command)' 'Cyan'
    foreach ($st in ($stages | Where-Object Run -gt 0 | Sort-Object { $_.Ms / $_.Run } -Descending | Select-Object -First 8)) {
        Say ('  {0,6:0.0}s/cmd  {1,4} cmds {2,7:0.0}s  {3}  [{4}]' -f ($st.Ms / 1000 / $st.Run), $st.Run, ($st.Ms / 1000), $st.Title, $st.Outcome)
    }
    Say ''
}

if ($steps.Count -gt 0) {
    Say 'COMMANDS (from per-command lines)' 'Cyan'
    foreach ($g in ($steps | Group-Object Command | Sort-Object { ($_.Group | Measure-Object Ms -Sum).Sum } -Descending | Select-Object -First 12)) {
        $sum = ($g.Group | Measure-Object Ms -Sum).Sum
        $max = ($g.Group | Measure-Object Ms -Maximum).Maximum
        $bad = @($g.Group | Where-Object Status -ne 'Finished').Count
        Say ('  {0,-14} {1,5}x  avg {2,5:0.0}s  max {3,5:0.0}s  not finished {4}' -f $g.Name, $g.Count, ($sum / $g.Count / 1000), ($max / 1000), $bad)
    }
    Say ''
}

$fallbackShare = 0.0
$quietShare = 0.0
if ($waitCount -gt 0) {
    Say ("WAITS (how the waits for AutoCAD ended, from {0} stage(s))" -f $waitStages) 'Cyan'
    Say ('  {0,-18} {1,6} {2,9} {3,9} {4,7}' -f 'exit', 'count', 'avg', 'total', 'share')
    $pathMs = ($waitPaths.Values | Measure-Object -Property Ms -Sum).Sum
    if (-not $pathMs) { $pathMs = 0.0 }
    foreach ($row in ($waitPaths.Values | Sort-Object Ms -Descending)) {
        $share = 0.0
        if ($pathMs -gt 0) { $share = $row.Ms / $pathMs }
        $avg = 0.0
        if ($row.Count -gt 0) { $avg = $row.Ms / $row.Count }
        $color = 'Gray'
        if ($FallbackExits -contains $row.Name) {
            $fallbackShare += $share
            if ($share -gt 0.1) { $color = 'Yellow' }
        }
        if ($row.Name -eq 'quiet' -or $row.Name -eq 'settle-quiet') { $quietShare += $share }
        Say ('  {0,-18} {1,6} {2,7:0}ms {3,8:0.0}s {4,6:0}%' -f $row.Name, $row.Count, $avg, ($row.Ms / 1000), (100 * $share)) $color
    }
    $perWait = $waitMs / $waitCount
    $typingShare = 0.0
    if ($waitStageMs -gt 0) { $typingShare = $waitMs / $waitStageMs }
    Say ('  All waits: {0} in {1:0.0} s (avg {2:0} ms per wait), {3:0}% of the {4:0.0} s these stages took' -f $waitCount, ($waitMs / 1000), $perWait, (100 * $typingShare), ($waitStageMs / 1000))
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
if ($typed -gt 0 -and $perCommand -gt 3) {
    Say ("  - Typing is slow: {0:0.0} s per AutoCAD command (aim for under 1 s). Look at the slowest stages above." -f $perCommand) 'White'; $hints++
}
if ($waitCount -gt 0 -and $fallbackShare -gt 0.3) {
    Say ("  - {0:0}% of the wait time ended on fallback timers (fallback-2s / settle-3s): the engine could not see that AutoCAD took the input. The 'Drafting: wait after ...' lines show which prompt signals AutoCAD gave." -f (100 * $fallbackShare)) 'White'; $hints++
}
elseif ($waitCount -gt 0 -and $quietShare -gt 0.5) {
    Say ("  - {0:0}% of the wait time ended on the quiet rule (no prompt event or command-line prompt seen). See the 'Drafting: wait after ...' lines: AutoCAD may not report its prompts here." -f (100 * $quietShare)) 'White'; $hints++
}
$notDone = @($stages | Where-Object Outcome -ne 'Completed').Count
if ($notDone -gt 0) { Say ("  - {0} drawing stage(s) did not complete: see PROBLEMS for the step and the prompt it stopped at." -f $notDone) 'White'; $hints++ }
$failedCalls = ($tools.Values | Measure-Object -Property Failed -Sum).Sum
if ($toolCalls -gt 0 -and $failedCalls -and ($failedCalls / $toolCalls) -gt 0.1) {
    Say ("  - {0:0}% of tool calls failed: the AI is retrying a lot (wasted time and tokens)." -f (100.0 * $failedCalls / $toolCalls)) 'White'; $hints++
}
if ($tools.ContainsKey('capture_view') -and $toolCalls -gt 0 -and ($tools['capture_view'].Calls / $toolCalls) -gt 0.3) {
    Say '  - Many screenshots (capture_view): numeric checks (check_drawing) are faster and more exact.' 'White'; $hints++
}
if ($hints -eq 0) { Say '  - Nothing stands out in this period.' 'White' }

if ($Save) {
    $target = $Save
    if (-not [System.IO.Path]::IsPathRooted($target)) { $target = Join-Path (Get-Location) $target }
    [System.IO.File]::WriteAllText($target, $out.ToString(), [System.Text.Encoding]::UTF8)
    Write-Host ''
    Write-Host "Saved: $target" -ForegroundColor DarkGray
}
