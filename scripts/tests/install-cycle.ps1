[CmdletBinding()]
param(
    [switch]$SkipScheduledTask,
    [switch]$SkipStartupRegistry,
    [switch]$LegacySmoke,
    [switch]$Child
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$sandbox = Join-Path $repo '.sandbox'
if (-not $Child) {
    $env:HQLIVE_TEST_PROFILE = Join-Path $sandbox ([guid]::NewGuid().ToString('N'))
    $env:HQLIVE_TEST_PYTHON = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
    $env:HQLIVE_TEST_SKIP_SCHEDULED_TASK = if ($SkipScheduledTask) { '1' } else { '0' }
    $env:HQLIVE_TEST_SKIP_STARTUP_REGISTRY = if ($SkipStartupRegistry) { '1' } else { '0' }
    $env:LOCALAPPDATA = Join-Path $env:HQLIVE_TEST_PROFILE 'Local'
    $env:APPDATA = Join-Path $env:HQLIVE_TEST_PROFILE 'Roaming'
    $env:USERPROFILE = Join-Path $env:HQLIVE_TEST_PROFILE 'Profile'
    $env:TEMP = Join-Path $env:HQLIVE_TEST_PROFILE 'Temp'
    $env:TMP = $env:TEMP
    $env:PSModuleAnalysisCachePath = Join-Path $env:TEMP 'PowerShellModuleAnalysisCache'
    $env:CLAUDE_CONFIG_DIR = Join-Path $env:USERPROFILE '.claude'
    $env:CODEX_HOME = Join-Path $env:USERPROFILE '.codex'
    $env:XDG_DATA_HOME = Join-Path $env:USERPROFILE '.local\share'
    foreach ($path in @($env:LOCALAPPDATA, $env:APPDATA, $env:USERPROFILE, $env:TEMP)) {
        New-Item -ItemType Directory -Path $path -Force | Out-Null
    }
    if ($LegacySmoke) {
        & "$PSHOME\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Child -LegacySmoke
    }
    else {
        & "$PSHOME\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Child
    }
    exit $LASTEXITCODE
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

$profileRoot = [IO.Path]::GetFullPath($env:HQLIVE_TEST_PROFILE)
Assert-True ($profileRoot.StartsWith("$sandbox\", [StringComparison]::OrdinalIgnoreCase)) 'Expected a disposable profile.'
foreach ($path in @($env:LOCALAPPDATA, $env:APPDATA, $env:USERPROFILE, $env:TEMP, $env:TMP,
        $env:CLAUDE_CONFIG_DIR, $env:CODEX_HOME, $env:XDG_DATA_HOME)) {
    Assert-True ([IO.Path]::GetFullPath($path).StartsWith("$profileRoot\", [StringComparison]::OrdinalIgnoreCase)) "Unexpected profile path: $path"
}
Write-Output "Test profile: $profileRoot (PowerShell $($PSVersionTable.PSVersion))"

$install = Join-Path $repo 'scripts\install.ps1'
$uninstall = Join-Path $repo 'scripts\uninstall.ps1'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskName = "HQLivePublic-Collector-$sid"
$taskDisabled = $env:HQLIVE_TEST_SKIP_SCHEDULED_TASK -eq '1'
$startupDisabled = $env:HQLIVE_TEST_SKIP_STARTUP_REGISTRY -eq '1'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$appRoot = Join-Path $env:LOCALAPPDATA 'HQLivePublic'
$programRoot = Join-Path $env:LOCALAPPDATA 'Programs\HQLivePublic'
$appExe = Join-Path $programRoot 'app\HQLivePublic.exe'
$dataDir = Join-Path $appRoot 'data'
$settingsPath = Join-Path $appRoot 'settings.json'
$manifestPath = Join-Path $appRoot 'install.json'
$shortcutPath = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\HQ Live Public.lnk'

function Get-PublicTask {
    try { Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction Stop }
    catch {
        if ($_.CategoryInfo.Category -ne 'ObjectNotFound') { throw }
    }
}

function Get-PublicRunValue {
    if (Test-Path -LiteralPath $runKey) {
        (Get-Item -LiteralPath $runKey).GetValue('HQLivePublic')
    }
}

function Read-Json([string]$Path) {
    Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
}

function Test-Doctor([string]$ExpectedData) {
    $manifest = Read-Json $manifestPath
    Assert-True ($manifest.data_dir -eq $ExpectedData) 'Manifest points at the wrong data folder.'
    $json = & $manifest.python_exe -I -m hqlive doctor --data $ExpectedData --json
    Assert-True ($LASTEXITCODE -eq 0) ("Doctor failed: " + ($json -join "`n"))
    $doctor = ($json -join "`n") | ConvertFrom-Json
    Assert-True ($doctor.ok -and $doctor.database.status -eq 'ok') 'Doctor or SQLite unhealthy.'
    $counts = $doctor.snapshot.heartbeat.run_counts
    foreach ($source in @('claude', 'codex', 'opencode')) {
        Assert-True ($doctor.sources.$source.status -eq 'available' -and $counts.$source -gt 0) "No collected runs from $source."
    }
    if (-not $taskDisabled) {
        Assert-True ((Get-PublicTask).State -eq 'Running') 'The installed collector task is not running.'
    }
    Write-Output "PASS doctor / SQLite / heartbeat $($doctor.snapshot.last_pass) / runs $($counts | ConvertTo-Json -Compress)"
}

function Close-PublicApp($Process) {
    $Process.Refresh()
    if ($Process.HasExited) { return }
    Assert-True ($Process.Path -eq $appExe) "Refusing to stop a process outside the test profile."
    if (-not $Process.CloseMainWindow() -or -not $Process.WaitForExit(5000)) {
        Stop-Process -InputObject $Process -Force
        $Process.WaitForExit()
    }
}

function Test-App([string]$EmptyData = '') {
    $launch = @{
        FilePath = $appExe
        WorkingDirectory = Split-Path -Parent $appExe
        PassThru = $true
    }
    if ($EmptyData) { $launch.ArgumentList = "--data `"$EmptyData`"" }
    $process = Start-Process @launch
    try {
        $alive = -not $process.WaitForExit(10000)
        Assert-True $alive "App exited during startup (code $($process.ExitCode))."
        $log = Join-Path $appRoot 'logs\app.log'
        $ready = Select-String -LiteralPath $log -SimpleMatch "[pid $($process.Id)] Window and tray initialized"
        Assert-True ([bool]$ready) 'App did not initialize its window and tray in the redirected profile.'
        Write-Output "PASS app initialized and alive after 10 seconds (pid $($process.Id), empty data $([bool]$EmptyData))"
    }
    finally { Close-PublicApp $process }
}

if (-not $taskDisabled) { Assert-True ($null -eq (Get-PublicTask)) "Public task already exists: $taskName" }
Assert-True ($null -eq (Get-PublicRunValue)) 'The public startup entry already exists.'

try {
    if ($LegacySmoke) {
        & (Join-Path $PSScriptRoot 'install-smoke.ps1') -AllowCurrentProfile -PythonExe $env:HQLIVE_TEST_PYTHON
    }
    else {
        & $env:HQLIVE_TEST_PYTHON (Join-Path $PSScriptRoot 'seed-profile.py') $dataDir
        Assert-True ($LASTEXITCODE -eq 0) 'Synthetic profile setup failed.'
        & $install -AppMode Source -PythonExe $env:HQLIVE_TEST_PYTHON -NoLaunch
        Assert-True (Test-Path -LiteralPath $shortcutPath -PathType Leaf) 'Start Menu shortcut missing.'
        $shell = New-Object -ComObject WScript.Shell
        Assert-True ($shell.CreateShortcut($shortcutPath).TargetPath -eq $appExe) 'Shortcut points outside the test profile.'
        Test-Doctor $dataDir
        if (-not $taskDisabled) {
            & "$PSHOME\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'scripts\check-after-reboot.ps1')
            Assert-True ($LASTEXITCODE -eq 0) 'Post-reboot verification script failed.'
        }
        Test-App
        Test-App (Join-Path $profileRoot 'empty data')

        $configPath = Join-Path $dataDir 'config.json'
        $config = Read-Json $configPath
        $config | Add-Member -NotePropertyName 'collect_interval_s' -NotePropertyValue 25 -Force
        $config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $configPath -Encoding UTF8
        $settings = Read-Json $settingsPath
        $settings | Add-Member -NotePropertyName 'reduce_transparency' -NotePropertyValue $true -Force
        $settings | Add-Member -NotePropertyName 'start_with_windows' -NotePropertyValue $true -Force
        $settings | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $settingsPath -Encoding UTF8
        $configHash = (Get-FileHash -LiteralPath $configPath).Hash
        $pricesHash = (Get-FileHash -LiteralPath (Join-Path $dataDir 'prices.json')).Hash

        & $install
        Get-Process -Name HQLivePublic -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq $appExe } | ForEach-Object { Close-PublicApp $_ }
        Test-Doctor $dataDir
        Assert-True ((Get-FileHash -LiteralPath $configPath).Hash -eq $configHash) 'Reinstall changed config.json.'
        Assert-True ((Get-FileHash -LiteralPath (Join-Path $dataDir 'prices.json')).Hash -eq $pricesHash) 'Reinstall changed prices.json.'
        Assert-True ((Read-Json $settingsPath).reduce_transparency) 'Reinstall changed user preferences.'
        if (-not $startupDisabled) {
            Assert-True ((Get-PublicRunValue) -eq ('"{0}" --minimized' -f $appExe)) 'Public startup entry was not reconciled.'
        }
        Write-Output 'PASS no-flags reinstall preserved settings, config and prices.'

        $spacedData = Join-Path $profileRoot 'moved data folder'
        $missingRelease = Join-Path $profileRoot 'no release assets'
        New-Item -ItemType Directory -Path $spacedData, $missingRelease | Out-Null
        Copy-Item -LiteralPath $configPath -Destination $spacedData
        $output = & $install -DataDir $spacedData -ReleaseDir $missingRelease -NoLaunch
        $output | Write-Output
        Assert-True ([bool]($output -match 'Falling back to -AppMode Source')) 'Auto fallback message missing.'
        Assert-True ((Read-Json $manifestPath).app_mode -eq 'Source') 'Auto did not install from source.'
        Assert-True ((Read-Json $settingsPath).data_folder -eq $spacedData) 'App data folder was not moved.'
        Test-Doctor $spacedData
        Write-Output 'PASS Auto reinstall with a spaced data folder.'

        & $uninstall
        & $uninstall
        foreach ($data in @($dataDir, $spacedData)) {
            Assert-True (Test-Path -LiteralPath (Join-Path $data 'usage.sqlite') -PathType Leaf) "Uninstall removed history in $data"
        }
        Assert-True ((Read-Json $settingsPath).reduce_transparency) 'Uninstall removed settings.'
        Write-Output 'PASS uninstall twice preserved history and settings.'
    }
}
finally {
    if (Test-Path -LiteralPath $manifestPath) { & $uninstall }
}

foreach ($path in @($programRoot, $shortcutPath, $manifestPath)) {
    Assert-True (-not (Test-Path -LiteralPath $path)) "Leftover installed path: $path"
}
Assert-True ($null -eq (Get-PublicRunValue)) 'Public startup entry remains.'
if (-not $taskDisabled) { Assert-True ($null -eq (Get-PublicTask)) 'Public scheduled task remains.' }
Write-Output 'PASS installed files, shortcut, and public startup entry are gone.'
