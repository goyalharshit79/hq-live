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
$taskName = "HQLivePublic-Collector-$sid"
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

$task = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
Report 'Collector task running' ($null -ne $task -and $task.State -eq 'Running') ($(if ($task) { "$taskName ($($task.State))" } else { "$taskName missing" }))

$snapshot = Join-Path $dataDir 'agents.json'
if (Test-Path -LiteralPath $snapshot -PathType Leaf) {
    $age = ((Get-Date) - (Get-Item -LiteralPath $snapshot).LastWriteTime).TotalSeconds
    Report 'agents.json fresh (< 60 s)' ($age -lt 60) ('{0:N0} s old' -f $age)
    $pass = $null
    $parseErr = $null
    if (Test-Path -LiteralPath $venvPython -PathType Leaf) {
        $readerCode = @'
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as fh:
    snap = json.load(fh)
hb = snap.get("heartbeats") if isinstance(snap, dict) else None
loc = hb.get("local") if isinstance(hb, dict) else None
val = loc.get("last_pass") if isinstance(loc, dict) else None
if isinstance(val, str) and val:
    print(val)
'@
        $lines = @($readerCode | & $venvPython -I - $snapshot 2>$null)
        if ($LASTEXITCODE -eq 0) {
            $pass = [string]($lines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Last 1)
            if ([string]::IsNullOrWhiteSpace($pass)) { $pass = $null }
        }
        else {
            $parseErr = "python json reader exited $LASTEXITCODE"
        }
    }
    else {
        try {
            $json = Get-Content -LiteralPath $snapshot -Raw -Encoding UTF8 | ConvertFrom-Json
            $pass = $json.heartbeats.local.last_pass
        }
        catch {
            $parseErr = $_.Exception.Message
        }
    }
    if ($parseErr) {
        Report 'agents.json valid JSON' $false $parseErr
    }
    else {
        Report 'local heartbeat after boot' ($null -ne $pass -and ([datetime]$pass) -gt $boot) "last_pass=$pass"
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

$runProps = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name HQLivePublic -ErrorAction SilentlyContinue
$autoStart = if ($runProps) { $runProps.HQLivePublic } else { $null }
$appExe = Join-Path $env:LOCALAPPDATA 'Programs\HQLivePublic\app\HQLivePublic.exe'
$appProcs = @(Get-Process -Name 'HQLivePublic' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq $appExe })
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
