[CmdletBinding()]
param([string]$Data = 'E:\HQ\live')
# Verifies HQ Live came back after a reboot: collector task on A, fresh snapshot, B pull, app process.
$ErrorActionPreference = 'Continue'
$ok = $true
function Report($name, $pass, $detail) {
    $mark = if ($pass) { 'PASS' } else { 'FAIL' }
    if (-not $pass) { $script:ok = $false }
    "{0}  {1,-28} {2}" -f $mark, $name, $detail
}

$boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
"Last boot: $boot"

$task = Get-ScheduledTask -TaskName 'HQLive-Collector-A' -ErrorAction SilentlyContinue
Report 'Collector task A running' ($task -and $task.State -eq 'Running') ($(if ($task) { $task.State } else { 'missing' }))

$snapshot = Join-Path $Data 'agents.json'
if (Test-Path $snapshot) {
    $age = ((Get-Date) - (Get-Item $snapshot).LastWriteTime).TotalSeconds
    Report 'agents.json fresh (< 60 s)' ($age -lt 60) ("{0:N0} s old" -f $age)
    $json = Get-Content $snapshot -Raw -Encoding UTF8 | ConvertFrom-Json
    $b = $json.machines.B
    Report 'B online via pull' ([bool]$b.online) ("online=$($b.online) collector_ok=$($b.collector_ok) last_seen=$($b.last_seen)")
    $pass = $json.heartbeats.A.last_pass
    Report 'A heartbeat after boot' ($pass -and ([datetime]$pass) -gt $boot) "last_pass=$pass"
} else {
    Report 'agents.json exists' $false 'missing'
}

$app = Get-Process HQLive -ErrorAction SilentlyContinue
$run = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue).HQLive
if ($run) { Report 'App started with Windows' ([bool]$app) ($(if ($app) { "pid $($app.Id)" } else { 'not running' })) }
else { "INFO  Start with Windows is off; app not expected to auto-start (running: $([bool]$app))" }

$log = Get-ChildItem (Join-Path $Data 'logs') -Filter 'collector-A*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($log) { "Last collector log lines:"; Get-Content $log.FullName -Tail 3 }

if ($ok) { 'RESULT: all checks passed' } else { 'RESULT: some checks failed' }
