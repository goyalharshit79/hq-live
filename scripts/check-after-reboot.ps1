[CmdletBinding()]
param(
    [string]$Data = ''
)

# Verifies HQ Live Public Edition came back after a reboot: collector task, fresh local heartbeat, doctor, and optional autostart.
$ErrorActionPreference = 'Continue'
$ok = $true

function Report {
    param([string]$Name, [bool]$Pass, [string]$Detail)
    $mark = if ($Pass) { 'PASS' } else { 'FAIL' }
    if (-not $Pass) { $script:ok = $false }
    '{0}  {1,-32} {2}' -f $mark, $Name, $Detail
}

$manifestPath = Join-Path $env:LOCALAPPDATA 'HQLivePublic\install.json'
$manifest = $null
if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    try { $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch {}
}

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskName = if ($manifest -and $manifest.task_name) { [string]$manifest.task_name } else { "HQLivePublic-Collector-$sid" }
$dataDir = if (-not [string]::IsNullOrWhiteSpace($Data)) {
    $Data
} elseif ($manifest -and $manifest.data_dir) {
    [string]$manifest.data_dir
} else {
    Join-Path $env:LOCALAPPDATA 'HQLivePublic\data'
}
$venvPython = if ($manifest -and $manifest.python_exe) {
    [string]$manifest.python_exe
} else {
    Join-Path $env:LOCALAPPDATA 'Programs\HQLivePublic\.venv\Scripts\python.exe'
}

$boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
"Last boot: $boot"
"Data folder: $dataDir"

$task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
Report 'Collector task running' ($null -ne $task -and $task.State -eq 'Running') ($(if ($task) { "$taskName ($($task.State))" } else { "$taskName missing" }))

$snapshot = Join-Path $dataDir 'agents.json'
if (Test-Path -LiteralPath $snapshot -PathType Leaf) {
    $age = ((Get-Date) - (Get-Item -LiteralPath $snapshot).LastWriteTime).TotalSeconds
    Report 'agents.json fresh (< 60 s)' ($age -lt 60) ('{0:N0} s old' -f $age)
    try {
        $json = Get-Content -LiteralPath $snapshot -Raw -Encoding UTF8 | ConvertFrom-Json
        $pass = $json.heartbeats.local.last_pass
        Report 'local heartbeat after boot' ($null -ne $pass -and ([datetime]$pass) -gt $boot) "last_pass=$pass"
    }
    catch {
        Report 'agents.json valid JSON' $false $_.Exception.Message
    }
}
else {
    Report 'agents.json exists' $false 'missing'
}

if (Test-Path -LiteralPath $venvPython -PathType Leaf) {
    $doctorOut = & $venvPython -I -m hqlive doctor --data $dataDir --json 2>$null
    $doctorExit = $LASTEXITCODE
    $doctorOk = $false
    if ($doctorExit -eq 0 -and $doctorOut) {
        try {
            $parsed = ($doctorOut -join "`n") | ConvertFrom-Json
            $doctorOk = [bool]$parsed.ok
        }
        catch {}
    }
    Report 'hqlive doctor healthy' ($doctorExit -eq 0 -and $doctorOk) "exit=$doctorExit"
}
else {
    Report 'Installed collector venv' $false "missing at $venvPython"
}

$runProps = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue
$autoStart = if ($runProps) { $runProps.HQLivePublic } else { $null }
$appProcs = Get-Process -Name 'HQLivePublic' -ErrorAction SilentlyContinue
if ($autoStart) {
    Report 'App started with Windows' ([bool]$appProcs) ($(if ($appProcs) { "pid $($appProcs[0].Id)" } else { 'not running' }))
}
else {
    "INFO  Start with Windows is off; app not expected to auto-start (running: $([bool]$appProcs))"
}

$log = Get-ChildItem -LiteralPath (Join-Path $dataDir 'logs') -Filter 'collector-local*.log' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($log) {
    'Last collector log lines:'
    Get-Content -LiteralPath $log.FullName -Tail 3
}

if ($ok) {
    'RESULT: all checks passed'
    exit 0
}
else {
    'RESULT: some checks failed'
    exit 1
}
