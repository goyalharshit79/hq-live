[CmdletBinding()]
param(
    [switch]$PurgeData
)

$ErrorActionPreference = 'Stop'

$localAppData = $env:LOCALAPPDATA
if ([string]::IsNullOrWhiteSpace($localAppData)) {
    throw 'LOCALAPPDATA is not set.'
}
$programsRoot = Join-Path $localAppData 'Programs'
$defaultInstallRoot = Join-Path $programsRoot 'HQLivePublic'
$appDataRoot = Join-Path $localAppData 'HQLivePublic'
$defaultDataDir = Join-Path $appDataRoot 'data'
$manifestPath = Join-Path $appDataRoot 'install.json'
$defaultShortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\HQ Live Public.lnk'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runValueName = 'HQLivePublic'

function Read-JsonFile {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    try {
        $raw = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
        if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
        return $raw | ConvertFrom-Json
    }
    catch { return $null }
}

function Write-JsonAtomic {
    param([string]$Path, [object]$Value)
    $tmp = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        $json = $Value | ConvertTo-Json -Depth 12
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [IO.File]::WriteAllText($tmp, $json + "`n", $utf8NoBom)
        Move-Item -LiteralPath $tmp -Destination $Path -Force
    }
    finally {
        if (Test-Path -LiteralPath $tmp) {
            Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
        }
    }
}

function Test-ExactOwnedDirectory {
    param(
        [string]$Candidate,
        [string]$ExpectedExact
    )
    if ([string]::IsNullOrWhiteSpace($Candidate) -or [string]::IsNullOrWhiteSpace($ExpectedExact)) { return $false }
    if (-not (Test-Path -LiteralPath $Candidate)) { return $false }
    $item = Get-Item -LiteralPath $Candidate -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
    $fullCandidate = [IO.Path]::GetFullPath($item.FullName).TrimEnd('\', '/')
    $fullExpected = [IO.Path]::GetFullPath($ExpectedExact).TrimEnd('\', '/')
    $root = [IO.Path]::GetPathRoot($fullCandidate).TrimEnd('\', '/')
    if ($fullCandidate -eq $root) { return $false }
    return $fullCandidate.Equals($fullExpected, [StringComparison]::OrdinalIgnoreCase)
}

$manifest = Read-JsonFile -Path $manifestPath
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskName = if ($manifest -and -not [string]::IsNullOrWhiteSpace($manifest.task_name)) {
    [string]$manifest.task_name
} else {
    "HQLivePublic-Collector-$sid"
}
$installRoot = if ($manifest -and -not [string]::IsNullOrWhiteSpace($manifest.install_root)) {
    [string]$manifest.install_root
} else {
    $defaultInstallRoot
}
$appExe = if ($manifest -and -not [string]::IsNullOrWhiteSpace($manifest.app_exe)) {
    [string]$manifest.app_exe
} else {
    Join-Path $installRoot 'app\HQLivePublic.exe'
}
$shortcutPath = if ($manifest -and -not [string]::IsNullOrWhiteSpace($manifest.shortcut_path)) {
    [string]$manifest.shortcut_path
} else {
    $defaultShortcut
}

# 1. Stop and unregister ONLY the public collector task.
$existingTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($existingTask) {
    try { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue } catch {}
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
}

# 2. Stop ONLY processes launched from our installed public paths.
$exeNorm = $appExe.TrimEnd('\', '/')
$venvNorm = (Join-Path $installRoot '.venv').TrimEnd('\', '/') + '\'
$procs = Get-CimInstance Win32_Process -Filter "Name='HQLivePublic.exe' OR Name='pythonw.exe' OR Name='python.exe'" -ErrorAction SilentlyContinue
foreach ($proc in $procs) {
    $path = $proc.ExecutablePath
    if ([string]::IsNullOrWhiteSpace($path)) { continue }
    if ($path.Equals($exeNorm, [StringComparison]::OrdinalIgnoreCase) -or
        $path.StartsWith($venvNorm, [StringComparison]::OrdinalIgnoreCase)) {
        Stop-Process -Id $proc.ProcessId -Force -ErrorAction SilentlyContinue
    }
}
Start-Sleep -Milliseconds 300

# 3. Remove owned Claude statusLine entry ONLY if it still matches what we wrote.
if ($manifest -and $manifest.PSObject.Properties['owned_statusline'] -and $null -ne $manifest.owned_statusline) {
    $owned = $manifest.owned_statusline
    $claudeSettings = [string]$owned.settings_path
    $ownedCmd = [string]$owned.command
    if (-not [string]::IsNullOrWhiteSpace($claudeSettings) -and (Test-Path -LiteralPath $claudeSettings -PathType Leaf)) {
        $parsed = Read-JsonFile -Path $claudeSettings
        if ($parsed -is [pscustomobject] -and $null -ne $parsed.PSObject.Properties['statusLine'] -and
            $parsed.statusLine -is [pscustomobject] -and
            $null -ne $parsed.statusLine.PSObject.Properties['command'] -and
            [string]$parsed.statusLine.command -eq $ownedCmd) {
            $parsed.PSObject.Properties.Remove('statusLine')
            Write-JsonAtomic -Path $claudeSettings -Value $parsed
            Write-Output "Removed owned Claude statusLine from $claudeSettings."
        }
    }
}

# 4. Remove public Start menu shortcut and HKCU startup entry.
if (Test-Path -LiteralPath $shortcutPath -PathType Leaf) {
    Remove-Item -LiteralPath $shortcutPath -Force
}
if ((Test-Path -LiteralPath $runKey) -and ((Get-Item -LiteralPath $runKey).GetValueNames() -contains $runValueName)) {
    Remove-ItemProperty -LiteralPath $runKey -Name $runValueName -ErrorAction SilentlyContinue
}

# 5. Remove ONLY the exact fixed public install root (%LOCALAPPDATA%\Programs\HQLivePublic).
if (Test-ExactOwnedDirectory -Candidate $installRoot -ExpectedExact $defaultInstallRoot) {
    Remove-Item -LiteralPath $installRoot -Recurse -Force
}
elseif (Test-Path -LiteralPath $installRoot) {
    Write-Warning "Skipping removal of unexpected install_root '$installRoot' (expected '$defaultInstallRoot')."
}

# 6. Preserve history, config, prices, and app settings unless -PurgeData is explicitly requested
#    and the data directory is the exact default public-owned data path.
if ($PurgeData) {
    $dataDir = if ($manifest -and -not [string]::IsNullOrWhiteSpace($manifest.data_dir)) {
        [string]$manifest.data_dir
    } else {
        $defaultDataDir
    }
    if (Test-ExactOwnedDirectory -Candidate $dataDir -ExpectedExact $defaultDataDir) {
        Remove-Item -LiteralPath $dataDir -Recurse -Force
    }
    elseif (Test-Path -LiteralPath $dataDir) {
        Write-Warning "Skipping recursive deletion of custom DataDir '$dataDir' for safety. Delete it manually if no longer needed."
    }

    foreach ($ownedFile in @('install.json', 'settings.json')) {
        $ownedFilePath = Join-Path $appDataRoot $ownedFile
        if (Test-Path -LiteralPath $ownedFilePath -PathType Leaf) {
            Remove-Item -LiteralPath $ownedFilePath -Force -ErrorAction SilentlyContinue
        }
    }
    $ownedLogsDir = Join-Path $appDataRoot 'logs'
    if (Test-ExactOwnedDirectory -Candidate $ownedLogsDir -ExpectedExact $ownedLogsDir) {
        Remove-Item -LiteralPath $ownedLogsDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ((Test-ExactOwnedDirectory -Candidate $appDataRoot -ExpectedExact $appDataRoot) -and
        (@(Get-ChildItem -LiteralPath $appDataRoot -Force -ErrorAction SilentlyContinue).Count -eq 0)) {
        Remove-Item -LiteralPath $appDataRoot -Force -ErrorAction SilentlyContinue
    }
}
elseif (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    Remove-Item -LiteralPath $manifestPath -Force -ErrorAction SilentlyContinue
}

Write-Output 'Uninstalled HQ Live Public Edition for the current user.'
