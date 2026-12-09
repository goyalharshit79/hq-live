<#
.SYNOPSIS
End-to-end smoke test for HQ Live Public Edition installation, upgrade recovery,
uninstall, sentinel preservation, and Python->C# snapshot contract compatibility.

.DESCRIPTION
Run ONLY inside a disposable Windows x64 user profile (or CI runner).
Modifies the current user's %LOCALAPPDATA%, Start Menu, and Scheduled Tasks.
#>
[CmdletBinding()]
param(
    [switch]$AllowCurrentProfile,
    [string]$PythonExe = ''
)

$ErrorActionPreference = 'Stop'

if (-not $AllowCurrentProfile -and $env:CI -ne 'true') {
    throw 'Refusing to run install-smoke.ps1 against an interactive profile without -AllowCurrentProfile (or CI=true). Run in a disposable Windows user profile.'
}

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$installScript = Join-Path $repoRoot 'scripts\install.ps1'
$uninstallScript = Join-Path $repoRoot 'scripts\uninstall.ps1'

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw "ASSERTION FAILED: $Message"
    }
}

$smokeRoot = Join-Path $env:LOCALAPPDATA 'HQ Live Smoke'
$dataDir = Join-Path $smokeRoot 'data folder'
$stagedReleaseDir = Join-Path $env:TEMP ('hqlive-smoke-release-' + [guid]::NewGuid().ToString('N'))

# Seed sentinel files mimicking a separate non-public installation to verify strict isolation.
$sentinelPrograms = Join-Path $env:LOCALAPPDATA 'Programs\HQLive\sentinel.txt'
$sentinelSettings = Join-Path $env:LOCALAPPDATA 'HQLive\settings.json'
$sentinelShortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\HQ Live.lnk'
$claudeDir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $env:USERPROFILE '.claude' }
$claudeSettings = Join-Path $claudeDir 'settings.json'
$existingStatusLineCmd = 'python "C:\Existing\custom_statusline.py"'

try {
    New-Item -ItemType Directory -Path (Split-Path -Parent $sentinelPrograms) -Force | Out-Null
    New-Item -ItemType Directory -Path (Split-Path -Parent $sentinelSettings) -Force | Out-Null
    New-Item -ItemType Directory -Path (Split-Path -Parent $sentinelShortcut) -Force | Out-Null
    New-Item -ItemType Directory -Path $claudeDir -Force | Out-Null
    [IO.File]::WriteAllText($sentinelPrograms, 'keep-programs-sentinel')
    [IO.File]::WriteAllText($sentinelSettings, '{"sentinel":true}')
    [IO.File]::WriteAllText($sentinelShortcut, 'keep-shortcut-sentinel')
    [IO.File]::WriteAllText($claudeSettings, (@{ statusLine = @{ type = 'command'; command = $existingStatusLineCmd } } | ConvertTo-Json))

    # Seed a current transcript so this test also exercises the source gate.
    $fixtureHome = Join-Path $smokeRoot 'fixture-claude'
    $fixtureProject = Join-Path $fixtureHome 'projects\smoke'
    New-Item -ItemType Directory -Path $fixtureProject,$dataDir -Force | Out-Null
    $fixtureTranscript = @{ type = 'user'; timestamp = (Get-Date).ToString('o'); message = @{ content = 'smoke fixture' } }
    [IO.File]::WriteAllText((Join-Path $fixtureProject 'smoke.jsonl'), (($fixtureTranscript | ConvertTo-Json -Compress) + [Environment]::NewLine))
    $fixtureConfig = @{ claude_home = $fixtureHome; sources = @{ claude_desktop = $false; codex = $false; opencode = $false } }
    [IO.File]::WriteAllText((Join-Path $dataDir 'config.json'), ($fixtureConfig | ConvertTo-Json))

    # 1. Source install into a path with spaces, with -EnableStatusLine (existing statusLine must survive).
    & $installScript -AppMode Source -PythonExe $PythonExe -DataDir $dataDir -EnableStatusLine -NoLaunch

    $manifestPath = Join-Path $env:LOCALAPPDATA 'HQLivePublic\install.json'
    Assert-True (Test-Path -LiteralPath $manifestPath -PathType Leaf) 'install.json missing after install.'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True (Test-Path -LiteralPath $manifest.app_exe -PathType Leaf) 'HQLivePublic.exe missing.'
    Assert-True (Test-Path -LiteralPath $manifest.shortcut_path -PathType Leaf) 'HQ Live Public.lnk missing.'
    if ($env:HQLIVE_TEST_SKIP_SCHEDULED_TASK -ne '1') {
        Assert-True ((Get-ScheduledTask -TaskName $manifest.task_name -TaskPath '\').State -eq 'Running') 'Scheduled task not running.'
    }

    # Verify pre-existing statusLine was preserved untouched.
    $claudeAfter = Get-Content -LiteralPath $claudeSettings -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($claudeAfter.statusLine.command -eq $existingStatusLineCmd) 'Pre-existing Claude statusLine was overwritten.'

    # Edit config.json and prices.json; verify reinstall preserves both AND reuses DataDir without flags.
    $cfgPath = Join-Path $dataDir 'config.json'
    $cfg = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $cfg | Add-Member -NotePropertyName collect_interval_s -NotePropertyValue 25 -Force
    $cfg | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $cfgPath -Encoding UTF8

    $pricesPath = Join-Path $dataDir 'prices.json'
    $customPricesMarker = '{"_note":"smoke-preserved","models":[]}'
    [IO.File]::WriteAllText($pricesPath, $customPricesMarker)

    # 2. Build a staged Release ZIP + SHA-256 from the installed publish directory.
    New-Item -ItemType Directory -Path $stagedReleaseDir -Force | Out-Null
    $zipPath = Join-Path $stagedReleaseDir 'HQLivePublic-win-x64.zip'
    $shaPath = "$zipPath.sha256"
    Compress-Archive -Path (Join-Path (Split-Path -Parent $manifest.app_exe) '*') -DestinationPath $zipPath -Force
    $validHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()

    # 3. Checksum mismatch must fail closed (both Release and Auto) AND preserve the existing working installation.
    [IO.File]::WriteAllText($shaPath, ('0' * 64) + "  HQLivePublic-win-x64.zip`n")
    foreach ($badMode in @('Release', 'Auto')) {
        $checksumFailed = $false
        try {
            & $installScript -AppMode $badMode -ReleaseDir $stagedReleaseDir -NoLaunch
        }
        catch {
            $checksumFailed = $true
        }
        Assert-True $checksumFailed "$badMode install with invalid checksum should have failed closed."
        Assert-True (Test-Path -LiteralPath $manifest.app_exe -PathType Leaf) "Existing app disappeared after failed $badMode checksum."
    }

    # 4. Valid staged Release reinstall without flags reuses DataDir and preserves config + prices.
    [IO.File]::WriteAllText($shaPath, "$validHash  HQLivePublic-win-x64.zip`n")
    & $installScript -AppMode Release -ReleaseDir $stagedReleaseDir -NoLaunch
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($manifest.app_mode -eq 'Release' -and $manifest.data_dir -eq $dataDir) 'Staged Release reinstall did not reuse DataDir.'

    $cfgAfter = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($cfgAfter.collect_interval_s -eq 25) 'User edit to config.json was not preserved on reinstall.'
    Assert-True ((Get-Content -LiteralPath $pricesPath -Raw -Encoding UTF8) -eq $customPricesMarker) 'User edit to prices.json was not preserved.'

    # Force a failure after the app directory has been swapped.
    $invalidData = Join-Path $smokeRoot 'invalid config'
    New-Item -ItemType Directory -Path $invalidData -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $invalidData 'config.json'), '{')
    $manifestHash = (Get-FileHash -LiteralPath $manifestPath).Hash
    $appHash = (Get-FileHash -LiteralPath $manifest.app_exe).Hash
    $initFailed = $false
    try {
        & $installScript -AppMode Release -ReleaseDir $stagedReleaseDir -DataDir $invalidData -NoLaunch
    }
    catch {
        if ($_.Exception.Message -notlike 'Collector init failed*') { throw }
        $initFailed = $true
    }
    Assert-True $initFailed 'Install with invalid config unexpectedly succeeded.'
    Assert-True ((Get-FileHash -LiteralPath $manifestPath).Hash -eq $manifestHash) 'Rollback changed the old manifest.'
    Assert-True ((Get-FileHash -LiteralPath $manifest.app_exe).Hash -eq $appHash) 'Rollback did not restore the app.'

    # 5. Installed doctor check must exit 0.
    $doctorJson = & $manifest.python_exe -I -m hqlive doctor --data $dataDir --json
    Assert-True ($LASTEXITCODE -eq 0) 'Installed hqlive doctor failed.'
    $doctor = ($doctorJson -join "`n") | ConvertFrom-Json
    Assert-True ($doctor.ok -eq $true) 'Doctor report ok != true.'

    # 6. Producer/consumer drift check: collect fixture-driven output in Python, then deserialize under .NET 10 via dotnet test.
    $contractDir = Join-Path $env:TEMP ('hqlive-contract-' + [guid]::NewGuid().ToString('N'))
    $prevContractEnv = $env:HQLIVE_CONTRACT_DATA_DIR
    try {
        $fixtureClaude = Join-Path $contractDir 'claude\projects\sample'
        New-Item -ItemType Directory -Path $fixtureClaude -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repoRoot 'collector\tests\fixtures\claude.jsonl') -Destination (Join-Path $fixtureClaude '00000000-0000-4000-8000-000000000001.jsonl')
        $contractData = Join-Path $contractDir 'data'
        New-Item -ItemType Directory -Path $contractData -Force | Out-Null
        (@{ claude_home = (Join-Path $contractDir 'claude'); history_days = 3650 } | ConvertTo-Json) |
            Set-Content -LiteralPath (Join-Path $contractData 'config.json') -Encoding UTF8
        & $manifest.python_exe -I -m hqlive run --once --data $contractData | Out-Null
        Assert-True ($LASTEXITCODE -eq 0) 'Contract fixture collection failed.'

        $env:HQLIVE_CONTRACT_DATA_DIR = $contractData
        & dotnet test (Join-Path $repoRoot 'app\tests\HqLive.Core.Tests') -c Release --filter 'FullyQualifiedName~SnapshotDeserializesCollectorContractOutput'
        Assert-True ($LASTEXITCODE -eq 0) 'C# .NET 10 SnapshotReader contract test failed for Python collector output.'
    }
    finally {
        if ($null -eq $prevContractEnv) {
            Remove-Item Env:HQLIVE_CONTRACT_DATA_DIR -ErrorAction SilentlyContinue
        }
        else {
            $env:HQLIVE_CONTRACT_DATA_DIR = $prevContractEnv
        }
        Remove-Item -LiteralPath $contractDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 7. Uninstall twice: second run must succeed, data retained, sentinels + existing statusLine intact.
    $manifest.shortcut_path = $sentinelShortcut
    $manifest.task_name = 'HQLivePublic-Smoke-Missing'
    $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    & $uninstallScript
    & $uninstallScript

    Assert-True (-not (Test-Path -LiteralPath $manifest.app_exe)) 'App still exists after uninstall.'
    $publicShortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\HQ Live Public.lnk'
    Assert-True (-not (Test-Path -LiteralPath $publicShortcut)) 'Public shortcut still exists after uninstall.'
    Assert-True (Test-Path -LiteralPath (Join-Path $dataDir 'usage.sqlite') -PathType Leaf) 'Historical SQLite DB was not preserved on uninstall.'
    Assert-True ((Get-Content -LiteralPath $sentinelPrograms -Raw) -eq 'keep-programs-sentinel') 'Sentinel programs file was damaged.'
    Assert-True ((Get-Content -LiteralPath $sentinelSettings -Raw) -eq '{"sentinel":true}') 'Sentinel settings file was damaged.'
    Assert-True ((Get-Content -LiteralPath $sentinelShortcut -Raw) -eq 'keep-shortcut-sentinel') 'Sentinel shortcut was damaged.'
    $claudeFinal = Get-Content -LiteralPath $claudeSettings -Raw -Encoding UTF8 | ConvertFrom-Json
    Assert-True ($claudeFinal.statusLine.command -eq $existingStatusLineCmd) 'Pre-existing Claude statusLine changed during uninstall.'

    Write-Output 'PASS: All install-smoke checks succeeded.'
}
finally {
    Remove-Item -LiteralPath $stagedReleaseDir -Recurse -Force -ErrorAction SilentlyContinue
}
