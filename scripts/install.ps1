[CmdletBinding()]
param(
    [ValidateSet('Auto', 'Release', 'Source')]
    [string]$AppMode = 'Auto',
    [string]$PythonExe = '',
    [string]$DataDir = '',
    [switch]$EnableStatusLine,
    [string]$ReleaseRepo = '',
    [string]$ReleaseDir = '',
    [switch]$NoLaunch,
    [switch]$AllowNoSources
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$repoRoot = Split-Path -Parent $PSScriptRoot
$localAppData = $env:LOCALAPPDATA
if ([string]::IsNullOrWhiteSpace($localAppData)) {
    throw 'LOCALAPPDATA is not set.'
}
$programsRoot = Join-Path $localAppData 'Programs'
$installRoot = Join-Path $programsRoot 'HQLivePublic'
$appDataRoot = Join-Path $localAppData 'HQLivePublic'
$manifestPath = Join-Path $appDataRoot 'install.json'
$settingsPath = Join-Path $appDataRoot 'settings.json'
$defaultDataDir = Join-Path $appDataRoot 'data'
$startMenuPrograms = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$shortcutPath = Join-Path $startMenuPrograms 'HQ Live Public.lnk'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runValueName = 'HQLivePublic'
$skipTaskForTest = $env:HQLIVE_TEST_SKIP_SCHEDULED_TASK -eq '1'
$skipStartupForTest = $env:HQLIVE_TEST_SKIP_STARTUP_REGISTRY -eq '1'

function Read-JsonFile {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $null
    }
    $raw = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    if ([string]::IsNullOrWhiteSpace($raw)) {
        return $null
    }
    return $raw | ConvertFrom-Json
}

function Write-JsonAtomic {
    param(
        [string]$Path,
        [object]$Value
    )
    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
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

function Resolve-LocalDirectory {
    param(
        [string]$RawPath,
        [string]$Label
    )
    if ([string]::IsNullOrWhiteSpace($RawPath)) {
        throw "$Label cannot be empty."
    }
    $expanded = [Environment]::ExpandEnvironmentVariables($RawPath.Trim())
    $provider = $null
    $drive = $null
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($expanded, [ref]$provider, [ref]$drive)
    if ($provider.Name -ne 'FileSystem') {
        throw "$Label must be a filesystem path: $RawPath"
    }
    if (-not [IO.Path]::IsPathRooted($resolved) -or $resolved.Length -lt 3 -or $resolved[1] -ne ':') {
        throw "$Label must be a full path on a local drive: $resolved"
    }
    $root = [IO.Path]::GetPathRoot($resolved)
    if ($resolved.TrimEnd('\', '/') -eq $root.TrimEnd('\', '/')) {
        throw "$Label cannot be a drive root: $resolved"
    }
    $driveInfo = New-Object IO.DriveInfo($root)
    if ($driveInfo.DriveType -eq [IO.DriveType]::Network) {
        throw "$Label must be on a local drive, not a network share: $resolved"
    }
    $clean = $resolved.TrimEnd('\', '/')
    if (Test-Path -LiteralPath $clean) {
        $item = Get-Item -LiteralPath $clean -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "$Label must be an ordinary directory (not a file or symlink): $clean"
        }
    }
    return $clean
}

function Test-WritableDirectory {
    param([string]$DirectoryPath)
    New-Item -ItemType Directory -Path $DirectoryPath -Force | Out-Null
    $probe = Join-Path $DirectoryPath ('.hqlive-write-probe-' + [guid]::NewGuid().ToString('N'))
    try {
        [IO.File]::WriteAllText($probe, 'ok')
    }
    finally {
        Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
    }
}

function Test-PythonCandidate {
    param(
        [string]$Command,
        [string[]]$PrefixArgs = @()
    )
    $probeCode = @'
import json, os, sys, venv
exe = sys.executable
pyw = os.path.join(os.path.dirname(exe), "pythonw.exe")
print(json.dumps({"exe": exe, "ver": list(sys.version_info[:3]), "has_pyw": os.path.isfile(pyw)}))
'@
    try {
        $outputLines = @($probeCode | & $Command @PrefixArgs -I - 2>$null)
        if ($LASTEXITCODE -ne 0 -or $outputLines.Count -eq 0) {
            return $null
        }
        $lastLine = [string]($outputLines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Last 1)
        if ([string]::IsNullOrWhiteSpace($lastLine)) {
            return $null
        }
        $info = $lastLine | ConvertFrom-Json
        if ($info.ver[0] -lt 3 -or ($info.ver[0] -eq 3 -and $info.ver[1] -lt 12)) {
            return $null
        }
        if (-not $info.has_pyw) {
            return $null
        }
        if (-not (Test-Path -LiteralPath $info.exe -PathType Leaf)) {
            return $null
        }
        return [string]$info.exe
    }
    catch {
        return $null
    }
}

function Read-SnapshotLastPass {
    param(
        [string]$SnapshotPath,
        [string]$PythonExe
    )
    if (-not (Test-Path -LiteralPath $SnapshotPath -PathType Leaf)) {
        return $null
    }
    $readerCode = @'
import json, sys
try:
    with open(sys.argv[1], "r", encoding="utf-8") as fh:
        snap = json.load(fh)
    hb = snap.get("heartbeats") if isinstance(snap, dict) else None
    loc = hb.get("local") if isinstance(hb, dict) else None
    val = loc.get("last_pass") if isinstance(loc, dict) else None
    if isinstance(val, str) and val:
        print(val)
except Exception:
    pass
'@
    try {
        $lines = @($readerCode | & $PythonExe -I - $SnapshotPath 2>$null)
        if ($LASTEXITCODE -eq 0 -and $lines.Count -gt 0) {
            $last = [string]($lines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Last 1)
            if (-not [string]::IsNullOrWhiteSpace($last)) {
                return $last.Trim()
            }
        }
    }
    catch {}
    return $null
}

function Resolve-PythonInterpreter {
    param(
        [string]$Requested,
        [string]$Recorded
    )
    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        $found = Test-PythonCandidate -Command $Requested
        if (-not $found) {
            throw "Requested Python interpreter '$Requested' is unavailable, older than 3.12, missing venv, or missing pythonw.exe."
        }
        return $found
    }
    if (-not [string]::IsNullOrWhiteSpace($Recorded)) {
        $found = Test-PythonCandidate -Command $Recorded
        if ($found) { return $found }
    }
    if (Get-Command py -ErrorAction SilentlyContinue) {
        $found = Test-PythonCandidate -Command 'py' -PrefixArgs @('-3')
        if ($found) { return $found }
    }
    if (Get-Command python -ErrorAction SilentlyContinue) {
        $found = Test-PythonCandidate -Command 'python'
        if ($found) { return $found }
    }
    throw 'Python 3.12+ with venv and pythonw.exe is required. Install Python 3.12+ (e.g. winget install Python.Python.3.13) and re-run.'
}

function Test-DotNet10Sdk {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        return $false
    }
    try {
        $sdks = & dotnet --list-sdks 2>$null
        if ($LASTEXITCODE -ne 0) { return $false }
        return [bool]($sdks | Where-Object { $_ -match '^10\.' })
    }
    catch {
        return $false
    }
}

function Get-RepoVersion {
    $versionFile = Join-Path $repoRoot 'VERSION'
    if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) {
        throw "VERSION file missing from $repoRoot."
    }
    $ver = (Get-Content -LiteralPath $versionFile -Raw -Encoding UTF8).Trim()
    if ([string]::IsNullOrWhiteSpace($ver)) {
        throw 'VERSION file is empty.'
    }
    return $ver
}

function Resolve-ReleaseRepoSlug {
    param([string]$Explicit)
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) {
        return $Explicit.Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($env:HQLIVE_RELEASE_REPO)) {
        return $env:HQLIVE_RELEASE_REPO.Trim()
    }
    if (Get-Command git -ErrorAction SilentlyContinue) {
        try {
            $remote = & git -C $repoRoot remote get-url origin 2>$null
            if ($LASTEXITCODE -eq 0 -and $remote -match 'github\.com[:/]([^/]+/[^/.]+?)(?:\.git)?$') {
                return $Matches[1]
            }
        }
        catch {}
    }
    return ''
}

function Verify-ZipChecksum {
    param(
        [string]$ZipPath,
        [string]$ShaPath
    )
    $rawLine = (Get-Content -LiteralPath $ShaPath -Raw -Encoding UTF8).Trim()
    if ($rawLine -notmatch '([0-9a-fA-F]{64})') {
        throw "Invalid SHA-256 file format: $ShaPath"
    }
    $expected = $Matches[1].ToLowerInvariant()
    $actual = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "Release ZIP checksum mismatch. Expected $expected, got $actual."
    }
}

function Test-PublishOutput {
    param([string]$AppDir)
    foreach ($rel in @('HQLivePublic.exe', 'HQLivePublic.pri', 'Assets\hq-live.ico')) {
        if (-not (Test-Path -LiteralPath (Join-Path $AppDir $rel) -PathType Leaf)) {
            throw "Published app output is missing required file: $rel"
        }
    }
}

function Fetch-ReleaseAssets {
    param(
        [string]$Version,
        [string]$RepoSlug,
        [string]$LocalReleaseDir,
        [string]$TempRoot
    )
    $zipName = 'HQLivePublic-win-x64.zip'
    $shaName = "$zipName.sha256"
    $zipPath = Join-Path $TempRoot $zipName
    $shaPath = Join-Path $TempRoot $shaName

    if (-not [string]::IsNullOrWhiteSpace($LocalReleaseDir)) {
        $srcZip = Join-Path $LocalReleaseDir $zipName
        $srcSha = Join-Path $LocalReleaseDir $shaName
        if (-not (Test-Path -LiteralPath $srcZip -PathType Leaf)) {
            return [pscustomobject]@{ Available = $false; Reason = "Release ZIP not found at $srcZip"; ZipPath = $null; ShaPath = $null }
        }
        if (-not (Test-Path -LiteralPath $srcSha -PathType Leaf)) {
            throw "Release ZIP found at $srcZip, but required SHA-256 file is missing at $srcSha."
        }
        Copy-Item -LiteralPath $srcZip -Destination $zipPath -Force | Out-Null
        Copy-Item -LiteralPath $srcSha -Destination $shaPath -Force | Out-Null
        return [pscustomobject]@{ Available = $true; Reason = $null; ZipPath = $zipPath; ShaPath = $shaPath }
    }

    if ([string]::IsNullOrWhiteSpace($RepoSlug)) {
        return [pscustomobject]@{
            Available = $false
            Reason = 'No GitHub release repository configured. Pass -ReleaseRepo <owner/repo>, set HQLIVE_RELEASE_REPO, or use -AppMode Source.'
            ZipPath = $null
            ShaPath = $null
        }
    }

    $baseUrl = "https://github.com/$RepoSlug/releases/download/v$Version"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    try {
        Invoke-WebRequest -Uri "$baseUrl/$zipName" -OutFile $zipPath -UseBasicParsing -TimeoutSec 20 | Out-Null
    }
    catch {
        return [pscustomobject]@{ Available = $false; Reason = $_.Exception.Message; ZipPath = $null; ShaPath = $null }
    }
    try {
        Invoke-WebRequest -Uri "$baseUrl/$shaName" -OutFile $shaPath -UseBasicParsing -TimeoutSec 20 | Out-Null
    }
    catch {
        throw "Downloaded release ZIP for v$Version, but required SHA-256 digest '$shaName' could not be downloaded: $($_.Exception.Message)"
    }
    return [pscustomobject]@{ Available = $true; Reason = $null; ZipPath = $zipPath; ShaPath = $shaPath }
}

function Install-StagedReleaseAssets {
    param(
        [string]$ZipPath,
        [string]$ShaPath,
        [string]$OutAppDir
    )
    Verify-ZipChecksum -ZipPath $ZipPath -ShaPath $ShaPath
    New-Item -ItemType Directory -Path $OutAppDir -Force | Out-Null
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $OutAppDir -Force
    Test-PublishOutput -AppDir $OutAppDir
}

function Stage-AppFromSource {
    param([string]$OutAppDir)
    if (-not (Test-DotNet10Sdk)) {
        throw '.NET 10 SDK is required for -AppMode Source. Install it (e.g. winget install Microsoft.DotNet.SDK.10) and re-run.'
    }
    $proj = Join-Path $repoRoot 'app\src\HqLive.App'
    if (-not (Test-Path -LiteralPath $proj -PathType Container)) {
        throw "App project directory not found: $proj"
    }
    New-Item -ItemType Directory -Path $OutAppDir -Force | Out-Null
    & dotnet publish $proj -c Release -r win-x64 --self-contained true -o $OutAppDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
    Test-PublishOutput -AppDir $OutAppDir
}

function Stop-OwnedProcesses {
    param(
        [string]$ExpectedExe,
        [string]$ExpectedVenvDir
    )
    $exeNorm = $ExpectedExe.TrimEnd('\', '/')
    $venvNorm = $ExpectedVenvDir.TrimEnd('\', '/') + '\'
    $procs = Get-Process -Name HQLivePublic, pythonw, python -ErrorAction SilentlyContinue
    foreach ($proc in $procs) {
        $path = $proc.Path
        if ([string]::IsNullOrWhiteSpace($path)) { continue }
        $isOurApp = $path.Equals($exeNorm, [StringComparison]::OrdinalIgnoreCase)
        $isOurVenv = $path.StartsWith($venvNorm, [StringComparison]::OrdinalIgnoreCase)
        if ($isOurApp -or $isOurVenv) {
            Stop-Process -InputObject $proc -Force -ErrorAction SilentlyContinue
        }
    }
}

function Register-CollectorTask {
    param(
        [string]$TaskName,
        [string]$PythonwExe,
        [string]$CollectorWorkdir,
        [string]$SelectedDataDir
    )
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $user = $identity.Name
    $arguments = "-I -m hqlive run --data ""$SelectedDataDir"""
    try {
        $action = New-ScheduledTaskAction -Execute $PythonwExe -Argument $arguments -WorkingDirectory $CollectorWorkdir
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
        $trigger.Delay = 'PT30S'
        $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
        $settings = New-ScheduledTaskSettingsSet `
            -RestartInterval (New-TimeSpan -Minutes 1) `
            -RestartCount 999 `
            -ExecutionTimeLimit ([TimeSpan]::Zero) `
            -StartWhenAvailable `
            -AllowStartIfOnBatteries `
            -DontStopIfGoingOnBatteries `
            -MultipleInstances IgnoreNew
        Register-ScheduledTask -TaskName $TaskName -TaskPath '\' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
    }
    catch {
        Write-Warning "Register-ScheduledTask failed ($($_.Exception.Message)); falling back to schtasks XML."
        $xmlPath = [IO.Path]::GetTempFileName()
        try {
            $sid = $identity.User.Value
            $xmlPython = [Security.SecurityElement]::Escape($PythonwExe)
            $xmlArgs = [Security.SecurityElement]::Escape($arguments)
            $xmlWorkdir = [Security.SecurityElement]::Escape($CollectorWorkdir)
            @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>$sid</UserId><Delay>PT30S</Delay></LogonTrigger></Triggers>
  <Principals><Principal id="Collector"><UserId>$sid</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>
  </Settings>
  <Actions Context="Collector"><Exec><Command>$xmlPython</Command><Arguments>$xmlArgs</Arguments><WorkingDirectory>$xmlWorkdir</WorkingDirectory></Exec></Actions>
</Task>
"@ | Set-Content -LiteralPath $xmlPath -Encoding Unicode
            & schtasks.exe /Create /TN $TaskName /XML $xmlPath /F | Out-Null
            if ($LASTEXITCODE -ne 0) {
                throw "schtasks failed to register $TaskName (exit $LASTEXITCODE)."
            }
        }
        finally {
            Remove-Item -LiteralPath $xmlPath -Force -ErrorAction SilentlyContinue
        }
    }
}

function Configure-OptionalStatusLine {
    param(
        [string]$VenvPython,
        [string]$StatusLineScript,
        [string]$SelectedDataDir,
        [object]$PreviousOwned
    )
    $claudeDir = if (-not [string]::IsNullOrWhiteSpace($env:CLAUDE_CONFIG_DIR)) {
        $env:CLAUDE_CONFIG_DIR.Trim()
    } else {
        Join-Path $env:USERPROFILE '.claude'
    }
    $claudeSettings = Join-Path $claudeDir 'settings.json'
    $command = '"{0}" -I "{1}" --data "{2}"' -f $VenvPython, $StatusLineScript, $SelectedDataDir

    if (-not (Test-Path -LiteralPath $claudeSettings -PathType Leaf)) {
        $doc = [ordered]@{
            statusLine = [ordered]@{
                type = 'command'
                command = $command
            }
        }
        Write-JsonAtomic -Path $claudeSettings -Value $doc
        Write-Information -MessageData "Configured Claude statusLine in $claudeSettings." -InformationAction Continue
        return [ordered]@{ settings_path = $claudeSettings; command = $command }
    }

    $raw = Get-Content -LiteralPath $claudeSettings -Raw -Encoding UTF8
    try {
        $parsed = $raw | ConvertFrom-Json
    }
    catch {
        Write-Warning "Claude settings file at $claudeSettings contains invalid JSON. Left untouched byte-for-byte."
        return $PreviousOwned
    }

    if ($null -eq $parsed -or $parsed -isnot [pscustomobject]) {
        Write-Warning "Claude settings file at $claudeSettings is not a JSON object. Left untouched."
        return $PreviousOwned
    }

    $existingProp = $parsed.PSObject.Properties['statusLine']
    if ($null -ne $existingProp -and $null -ne $existingProp.Value) {
        $existingCmd = $null
        if ($existingProp.Value -is [pscustomobject] -and $null -ne $existingProp.Value.PSObject.Properties['command']) {
            $existingCmd = [string]$existingProp.Value.command
        }
        $prevCmd = $null
        if ($null -ne $PreviousOwned) {
            if ($PreviousOwned -is [collections.IDictionary] -and $PreviousOwned.Contains('command')) {
                $prevCmd = [string]$PreviousOwned['command']
            }
            elseif ($null -ne $PreviousOwned.PSObject.Properties['command']) {
                $prevCmd = [string]$PreviousOwned.command
            }
        }

        if ($existingCmd -ne $command -and ($null -eq $prevCmd -or $existingCmd -ne $prevCmd)) {
            Write-Information -MessageData "Preserved existing Claude statusLine in $claudeSettings." -InformationAction Continue
            return $null
        }
    }

    $newStatusLine = [pscustomobject]@{ type = 'command'; command = $command }
    if ($null -eq $existingProp) {
        $parsed | Add-Member -NotePropertyName 'statusLine' -NotePropertyValue $newStatusLine
    }
    else {
        $parsed.statusLine = $newStatusLine
    }
    Write-JsonAtomic -Path $claudeSettings -Value $parsed
    Write-Information -MessageData "Configured Claude statusLine in $claudeSettings." -InformationAction Continue
    return [ordered]@{ settings_path = $claudeSettings; command = $command }
}

# --- 1. Load previous install choices when re-running without explicit flags ---
$prior = Read-JsonFile -Path $manifestPath
if (-not $PSBoundParameters.ContainsKey('DataDir') -and $prior -and -not [string]::IsNullOrWhiteSpace($prior.data_dir)) {
    $DataDir = [string]$prior.data_dir
}
if ([string]::IsNullOrWhiteSpace($DataDir)) {
    $DataDir = $defaultDataDir
}
if (-not $PSBoundParameters.ContainsKey('EnableStatusLine') -and $prior -and $prior.enable_statusline -eq $true) {
    $EnableStatusLine = $true
}
$recordedBasePython = if ($prior -and -not [string]::IsNullOrWhiteSpace($prior.base_python)) { [string]$prior.base_python } else { '' }

# --- 2. Preflight checks (before touching any running public installation) ---
if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'HQ Live Public Edition requires 64-bit Windows (x64).'
}
$osBuild = [Environment]::OSVersion.Version.Build
if ($osBuild -lt 17763) {
    throw "Windows build 17763 (Windows 10 1809) or newer is required; found build $osBuild."
}

$resolvedDataDir = Resolve-LocalDirectory -RawPath $DataDir -Label 'DataDir'
$resolvedInstallRoot = Resolve-LocalDirectory -RawPath $installRoot -Label 'InstallRoot'
$cmp = [StringComparison]::OrdinalIgnoreCase
if ("$resolvedDataDir\".StartsWith("$resolvedInstallRoot\", $cmp) -or
    "$resolvedInstallRoot\".StartsWith("$resolvedDataDir\", $cmp)) {
    throw 'DataDir and the application install folder must be separate.'
}
foreach ($forbidden in @('agents-A.json', 'agents-B.json', 'HQLive.exe')) {
    if (Test-Path -LiteralPath (Join-Path $resolvedDataDir $forbidden) -PathType Leaf) {
        throw "Refusing to use DataDir '$resolvedDataDir' because it contains '$forbidden' from another installation."
    }
}

Test-WritableDirectory -DirectoryPath $programsRoot
Test-WritableDirectory -DirectoryPath $appDataRoot
Test-WritableDirectory -DirectoryPath $resolvedDataDir
Test-WritableDirectory -DirectoryPath $startMenuPrograms

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskName = "HQLivePublic-Collector-$sid"
if (-not $skipTaskForTest) {
    try {
        $null = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction Stop
    }
    catch {
        if ($_.CategoryInfo.Category -ne 'ObjectNotFound') {
            throw "Windows Task Scheduler access is unavailable: $($_.Exception.Message)"
        }
    }
}

$basePython = Resolve-PythonInterpreter -Requested $PythonExe -Recorded $recordedBasePython
$version = Get-RepoVersion
$repoSlug = Resolve-ReleaseRepoSlug -Explicit $ReleaseRepo

$collectorSrc = Join-Path $repoRoot 'collector\hqlive'
$statuslineSrc = Join-Path $repoRoot 'statusline\statusline.py'
if (-not (Test-Path -LiteralPath (Join-Path $collectorSrc '__main__.py') -PathType Leaf)) {
    throw "Collector package missing from $collectorSrc."
}
if (-not (Test-Path -LiteralPath $statuslineSrc -PathType Leaf)) {
    throw "Statusline helper missing from $statuslineSrc."
}

# --- 3. Stage the app and runtime payload BEFORE stopping any existing install ---
$stagingId = [guid]::NewGuid().ToString('N')
$stagingRoot = Join-Path $programsRoot ".HQLivePublic-staging-$stagingId"
$downloadTemp = Join-Path $env:TEMP "hqlivepublic-stage-$stagingId"
$backupRoot = Join-Path $programsRoot ".HQLivePublic-backup-$stagingId"
$effectiveMode = $AppMode
$swapped = $false
$backedUp = $false
$taskStopped = $false
$taskRegistered = $false
$sourceFailureExitCode = 0
$settingsUpdated = $false
$priorSettingsExisted = Test-Path -LiteralPath $settingsPath -PathType Leaf
$priorSettingsBytes = if ($priorSettingsExisted) { [IO.File]::ReadAllBytes($settingsPath) } else { $null }
$hadShortcutBefore = Test-Path -LiteralPath $shortcutPath -PathType Leaf
$shortcutCreated = $false
$hadRunValueBefore = -not $skipStartupForTest -and (Test-Path -LiteralPath $runKey) -and
    ((Get-Item -LiteralPath $runKey).GetValueNames() -contains $runValueName)
$priorRunValue = if ($hadRunValueBefore) { (Get-ItemProperty -LiteralPath $runKey -Name $runValueName).$runValueName } else { $null }
$runValueModified = $false

try {
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    New-Item -ItemType Directory -Path $downloadTemp -Force | Out-Null
    $stagedApp = Join-Path $stagingRoot 'app'

    if ($AppMode -eq 'Source') {
        Write-Output 'Staging app from local source checkout...'
        Stage-AppFromSource -OutAppDir $stagedApp
        $effectiveMode = 'Source'
    }
    elseif ($AppMode -eq 'Release') {
        Write-Output "Staging app from release v$version..."
        $release = Fetch-ReleaseAssets -Version $version -RepoSlug $repoSlug -LocalReleaseDir $ReleaseDir -TempRoot $downloadTemp
        if (-not $release.Available) {
            throw "Release v$version unavailable: $($release.Reason)"
        }
        Install-StagedReleaseAssets -ZipPath $release.ZipPath -ShaPath $release.ShaPath -OutAppDir $stagedApp
        $effectiveMode = 'Release'
    }
    else {
        Write-Output "Checking for release v$version..."
        $release = Fetch-ReleaseAssets -Version $version -RepoSlug $repoSlug -LocalReleaseDir $ReleaseDir -TempRoot $downloadTemp
        if ($release.Available) {
            # Fail closed on checksum mismatch, corrupt archive, or incomplete payload.
            Install-StagedReleaseAssets -ZipPath $release.ZipPath -ShaPath $release.ShaPath -OutAppDir $stagedApp
            $effectiveMode = 'Release'
        }
        elseif (Test-DotNet10Sdk) {
            Write-Output "Release v$version is unavailable ($($release.Reason)). Falling back to -AppMode Source with local .NET 10 SDK."
            Stage-AppFromSource -OutAppDir $stagedApp
            $effectiveMode = 'Source'
        }
        else {
            throw "Release v$version is unavailable ($($release.Reason)) and .NET 10 SDK is not installed for source builds. Install .NET 10 SDK and pass -AppMode Source."
        }
    }

    # Copy only named runtime files (never the whole repo or runtime data).
    $stagedCollector = Join-Path $stagingRoot 'collector'
    New-Item -ItemType Directory -Path $stagedCollector -Force | Out-Null
    Copy-Item -LiteralPath $collectorSrc -Destination $stagedCollector -Recurse -Force
    Get-ChildItem -LiteralPath $stagedCollector -Directory -Recurse -Filter '__pycache__' -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

    $stagedStatuslineDir = Join-Path $stagingRoot 'statusline'
    New-Item -ItemType Directory -Path $stagedStatuslineDir -Force | Out-Null
    Copy-Item -LiteralPath $statuslineSrc -Destination (Join-Path $stagedStatuslineDir 'statusline.py') -Force

    # Capture previous heartbeat timestamp safely (handles empty model keys / unreadable snapshots).
    $previousLastPass = Read-SnapshotLastPass -SnapshotPath (Join-Path $resolvedDataDir 'agents.json') -PythonExe $basePython

    # --- 4. Stop ONLY our existing public task and public processes, then swap ---
    $installedExe = Join-Path $resolvedInstallRoot 'app\HQLivePublic.exe'
    $installedVenv = Join-Path $resolvedInstallRoot '.venv'
    if (-not $skipTaskForTest) {
        Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
        $taskStopped = $true
    }
    Stop-OwnedProcesses -ExpectedExe $installedExe -ExpectedVenvDir $installedVenv
    Start-Sleep -Milliseconds 300

    if (Test-Path -LiteralPath $resolvedInstallRoot) {
        Move-Item -LiteralPath $resolvedInstallRoot -Destination $backupRoot -Force
        $backedUp = $true
    }
    Move-Item -LiteralPath $stagingRoot -Destination $resolvedInstallRoot -Force
    $swapped = $true

    # Create venv at its final stable path so launchers and .pth are exact.
    & $basePython -I -m venv --without-pip $installedVenv
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to create virtual environment at $installedVenv (exit $LASTEXITCODE)."
    }
    $venvPython = Join-Path $installedVenv 'Scripts\python.exe'
    $venvPythonw = Join-Path $installedVenv 'Scripts\pythonw.exe'
    if (-not (Test-Path -LiteralPath $venvPython -PathType Leaf) -or -not (Test-Path -LiteralPath $venvPythonw -PathType Leaf)) {
        throw "Virtual environment at $installedVenv is missing python.exe or pythonw.exe."
    }
    $collectorInstalled = Join-Path $resolvedInstallRoot 'collector'
    $pthPath = Join-Path $installedVenv 'Lib\site-packages\hqlive.pth'
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($pthPath, "..\..\..\collector`n", $utf8NoBom)

    # --- 5. Seed prices if missing and initialize collector config ---
    $pricesDest = Join-Path $resolvedDataDir 'prices.json'
    $pricesSrc = Join-Path $repoRoot 'prices.json'
    if (-not (Test-Path -LiteralPath $pricesDest -PathType Leaf) -and (Test-Path -LiteralPath $pricesSrc -PathType Leaf)) {
        Copy-Item -LiteralPath $pricesSrc -Destination $pricesDest -Force
    }

    $initOut = & $venvPython -I -m hqlive init --data $resolvedDataDir --json
    if ($LASTEXITCODE -ne 0) {
        $initOut | Write-Output
        throw "Collector init failed. Check config.json in $resolvedDataDir."
    }

    $sourceReport = ($initOut -join "`n") | ConvertFrom-Json
    $sourceRows = @($sourceReport.sources.PSObject.Properties | Where-Object Name -ne 'statusline')
    $foundSources = @($sourceRows | Where-Object { $_.Value.status -eq 'found' })
    $hasTranscriptSource = @($foundSources | Where-Object Name -ne 'claude_desktop').Count -gt 0
    $unreadableSources = @($sourceRows | Where-Object { $_.Value.status -eq 'unreadable' })
    Write-Output ('{0,-16} {1,-15} {2,8}  {3,-29} {4}' -f 'Source','Status','Sessions','Newest','Path')
    foreach ($row in $sourceRows) {
        $source = $row.Value
        Write-Output ('{0,-16} {1,-15} {2,8}  {3,-29} {4}' -f $row.Name,$source.status,$source.session_count,$source.newest_at,$source.path)
        if ($source.status -ne 'found') {
            Write-Output "  $($source.detail). $($source.hint)"
        }
    }
    if ((-not $hasTranscriptSource) -or ($unreadableSources.Count -gt 0)) {
        Write-Warning '========== HQ LIVE AGENT DATA DISCOVERY =========='
        if (-not $hasTranscriptSource) {
            Write-Warning 'No usable agent session data was found. Run a local coding task or set the correct source path in config.json.'
        }
        foreach ($row in $unreadableSources) {
            Write-Warning "$($row.Name) at $($row.Value.path) - $($row.Value.detail). $($row.Value.hint)"
        }
        Write-Warning "See 'Find the user''s agent data' in AGENTS.md. Use -AllowNoSources to continue with these warnings."
        Write-Warning '=================================================='
        if (-not $AllowNoSources) {
            $sourceFailureExitCode = 20
            throw 'Agent data discovery failed (exit code 20).'
        }
    }

    # --- 6. Register and start collector task, wait for a NEW healthy heartbeat ---
    if ($skipTaskForTest) {
        Write-Warning 'Test mode: running the installed collector once without Task Scheduler.'
        & $venvPython -I -m hqlive run --once --data $resolvedDataDir
        if ($LASTEXITCODE -ne 0) { throw "Collector test pass failed with exit code $LASTEXITCODE." }
    }
    else {
        Register-CollectorTask -TaskName $taskName -PythonwExe $venvPythonw -CollectorWorkdir $collectorInstalled -SelectedDataDir $resolvedDataDir
        $taskRegistered = $true
        Start-ScheduledTask -TaskName $taskName -TaskPath '\'
    }

    $deadline = (Get-Date).AddSeconds(30)
    $healthy = $false
    $parsedDoctor = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $doctorOut = & $venvPython -I -m hqlive doctor --data $resolvedDataDir --json --collection-only 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($doctorOut)) {
            $parsedDoctor = ($doctorOut -join "`n") | ConvertFrom-Json
            $newLastPass = $parsedDoctor.snapshot.last_pass
            if ($parsedDoctor.ok -eq $true -and -not [string]::IsNullOrWhiteSpace($newLastPass) -and $newLastPass -ne $previousLastPass) {
                $healthy = $true
                break
            }
        }
    }
    if (-not $healthy) {
        throw "Collector task '$taskName' did not produce a new healthy heartbeat within 30 seconds."
    }

    $firstPass = $parsedDoctor.snapshot.heartbeat
    foreach ($row in $foundSources) {
        $name = $row.Name
        $count = if ($name -eq 'claude_desktop') { $firstPass.desktop_matches } else { $firstPass.run_counts.$name }
        if ($count -gt 0) {
            $unit = if ($name -eq 'claude_desktop') { 'linked session(s)' } else { 'run(s)' }
            Write-Output "First collector pass: $name produced $count $unit."
            continue
        }
        $reason = if ($name -eq 'claude_desktop') {
            'Desktop metadata had no matching Claude Code transcript in this pass. Check claude_home and run a new desktop Code task.'
        }
        else {
            "Check the first-pass diagnostics and configured path. Sessions outside history_days ($($parsedDoctor.history_days)) are skipped. Run a fresh task and check doctor --json."
        }
        Write-Warning "First collector pass: $name produced zero runs. $reason"
    }
    if ($firstPass.errors -or $firstPass.skipped_zst) {
        Write-Warning '========== HQ LIVE FIRST COLLECTOR PASS =========='
        foreach ($issue in $firstPass.errors) { Write-Warning $issue }
        if ($firstPass.skipped_zst) {
            Write-Warning 'Codex compressed rollouts require Python 3.14 or later.'
        }
        Write-Warning '=================================================='
        if (@($firstPass.errors | Where-Object { $_ -like 'prices.json:*' -or $_ -like 'limits statusline:*' }).Count -gt 0) {
            throw 'Collector reported an output configuration error.'
        }
        if (-not $AllowNoSources) {
            $sourceFailureExitCode = 20
            throw 'The first collector pass reported agent data errors (exit code 20).'
        }
    }

    # --- 7. Persist app data_folder (only after heartbeat succeeds) and optional status line ---
    $appSettingsObj = Read-JsonFile -Path $settingsPath
    if ($null -eq $appSettingsObj -or $appSettingsObj -isnot [pscustomobject]) {
        $appSettingsObj = [pscustomobject]@{ data_folder = $resolvedDataDir }
    }
    elseif ($null -eq $appSettingsObj.PSObject.Properties['data_folder']) {
        $appSettingsObj | Add-Member -NotePropertyName 'data_folder' -NotePropertyValue $resolvedDataDir
    }
    else {
        $appSettingsObj.data_folder = $resolvedDataDir
    }
    Write-JsonAtomic -Path $settingsPath -Value $appSettingsObj
    $settingsUpdated = $true

    $ownedStatusLine = if ($prior -and $prior.PSObject.Properties['owned_statusline']) { $prior.owned_statusline } else { $null }
    $installedStatusline = Join-Path $resolvedInstallRoot 'statusline\statusline.py'
    if ($EnableStatusLine) {
        $ownedStatusLine = Configure-OptionalStatusLine `
            -VenvPython $venvPython `
            -StatusLineScript $installedStatusline `
            -SelectedDataDir $resolvedDataDir `
            -PreviousOwned $ownedStatusLine
    }

    # --- 8. Start menu shortcut, reconcile startup entry with settings.json, manifest ---
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $installedExe
    $shortcut.WorkingDirectory = Split-Path -Parent $installedExe
    $shortcut.Description = 'HQ Live Public Edition - local AI agent monitor'
    $shortcut.Save()
    if (-not $hadShortcutBefore) {
        $shortcutCreated = $true
    }

    $hasStartProp = $null -ne $appSettingsObj.PSObject.Properties['start_with_windows']
    $startWithWindows = $hasStartProp -and ($appSettingsObj.start_with_windows -eq $true)
    if (-not $skipStartupForTest -and ($startWithWindows -or ($hadRunValueBefore -and -not $hasStartProp))) {
        if (-not (Test-Path -LiteralPath $runKey)) {
            New-Item -Path $runKey -Force | Out-Null
        }
        Set-ItemProperty -LiteralPath $runKey -Name $runValueName -Value ('"{0}" --minimized' -f $installedExe)
        $runValueModified = $true
    }
    elseif ($hadRunValueBefore -and $hasStartProp -and -not $startWithWindows) {
        Remove-ItemProperty -LiteralPath $runKey -Name $runValueName
        $runValueModified = $true
    }

    $manifest = [ordered]@{
        schema = 1
        version = $version
        installed_at = (Get-Date).ToString('o')
        app_mode = $effectiveMode
        install_root = $resolvedInstallRoot
        app_exe = $installedExe
        collector_dir = $collectorInstalled
        statusline_script = $installedStatusline
        python_exe = $venvPython
        pythonw_exe = $venvPythonw
        base_python = $basePython
        data_dir = $resolvedDataDir
        task_name = $taskName
        shortcut_path = $shortcutPath
        enable_statusline = [bool]$EnableStatusLine
        owned_statusline = $ownedStatusLine
    }
    Write-JsonAtomic -Path $manifestPath -Value $manifest

    if (Test-Path -LiteralPath $backupRoot) {
        Remove-Item -LiteralPath $backupRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Output "Installed HQ Live Public Edition v$version ($effectiveMode) to $resolvedInstallRoot."
    Write-Output "Data folder: $resolvedDataDir"
    if (-not $skipTaskForTest) { Write-Output "Collector task: $taskName" }
}
catch {
    $failure = $_
    Write-Warning "Install failed: $($failure.Exception.Message)"
    if ($settingsUpdated) {
        try {
            if ($priorSettingsExisted) {
                [IO.File]::WriteAllBytes($settingsPath, $priorSettingsBytes)
            }
            elseif (Test-Path -LiteralPath $settingsPath -PathType Leaf) {
                Remove-Item -LiteralPath $settingsPath -Force -ErrorAction SilentlyContinue
            }
        }
        catch {}
    }
    if ($runValueModified) {
        try {
            if ($hadRunValueBefore) {
                if (-not (Test-Path -LiteralPath $runKey)) { New-Item -Path $runKey -Force | Out-Null }
                Set-ItemProperty -LiteralPath $runKey -Name $runValueName -Value $priorRunValue
            }
            elseif ((Test-Path -LiteralPath $runKey) -and ((Get-Item -LiteralPath $runKey).GetValueNames() -contains $runValueName)) {
                Remove-ItemProperty -LiteralPath $runKey -Name $runValueName -ErrorAction SilentlyContinue
            }
        }
        catch {}
    }
    if ($backedUp) {
        Write-Warning 'Restoring previous working HQ Live Public installation...'
        if ($taskRegistered) { Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue }
        Stop-OwnedProcesses -ExpectedExe (Join-Path $resolvedInstallRoot 'app\HQLivePublic.exe') -ExpectedVenvDir (Join-Path $resolvedInstallRoot '.venv')
        Start-Sleep -Milliseconds 300
        if (Test-Path -LiteralPath $resolvedInstallRoot) {
            Remove-Item -LiteralPath $resolvedInstallRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
        Move-Item -LiteralPath $backupRoot -Destination $resolvedInstallRoot -Force
    }
    elseif ($swapped) {
        Write-Warning 'Rolling back failed first HQ Live Public installation...'
        if ($taskRegistered) {
            try { Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue } catch {}
            try { Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false -ErrorAction SilentlyContinue } catch {}
        }
        Stop-OwnedProcesses -ExpectedExe (Join-Path $resolvedInstallRoot 'app\HQLivePublic.exe') -ExpectedVenvDir (Join-Path $resolvedInstallRoot '.venv')
        Start-Sleep -Milliseconds 300
        if (Test-Path -LiteralPath $resolvedInstallRoot) {
            Remove-Item -LiteralPath $resolvedInstallRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    if ($taskStopped -and $prior -and $prior.pythonw_exe -and $prior.collector_dir -and $prior.data_dir) {
        try {
            if ($taskRegistered) {
                Register-CollectorTask -TaskName $taskName -PythonwExe $prior.pythonw_exe -CollectorWorkdir $prior.collector_dir -SelectedDataDir $prior.data_dir
            }
            Start-ScheduledTask -TaskName $taskName -TaskPath '\'
        }
        catch { Write-Warning "Could not restart the previous collector task: $($_.Exception.Message)" }
    }
    if ($shortcutCreated -and (Test-Path -LiteralPath $shortcutPath -PathType Leaf)) {
        Remove-Item -LiteralPath $shortcutPath -Force -ErrorAction SilentlyContinue
    }
    if ($sourceFailureExitCode -ne 0) { exit $sourceFailureExitCode }
    throw $failure
}

finally {
    if (Test-Path -LiteralPath $stagingRoot) {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $downloadTemp) {
        Remove-Item -LiteralPath $downloadTemp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not $NoLaunch) {
    try {
        Start-Process -FilePath $installedExe -WorkingDirectory (Split-Path -Parent $installedExe)
    }
    catch { Write-Warning "HQ Live Public Edition was installed, but could not launch: $($_.Exception.Message)" }
}
