# Agent Setup Runbook — HQ Live Public Edition

This runbook lets any coding agent install, verify, repair, or uninstall **HQ Live Public Edition** for the current Windows x64 user account using only this repository.

## 1. Clone and enter the checkout

Clone the default `main` branch from the supplied repository URL into a user-writable local folder (never inside `%LOCALAPPDATA%\Programs\HQLivePublic` or the data folder) and verify the active branch:

```powershell
$checkout = Join-Path $env:USERPROFILE 'src\hq-live'
git clone --branch main <REPO_URL> $checkout
Set-Location -LiteralPath $checkout
$branch = (git branch --show-current).Trim()
if ($branch -ne 'main') { throw "Expected branch 'main', got '$branch'" }
```

## 2. Preflight prerequisites

Verify the machine meets the requirements before running the installer:

```powershell
# 1. Windows x64, build 17763+ (Windows 10 1809 or newer)
[Environment]::Is64BitOperatingSystem
[Runtime.InteropServices.RuntimeInformation]::OSArchitecture
[Environment]::OSVersion.Version.Build

# 2. Python 3.12+ with venv and pythonw.exe (3.14+ adds zstd support for compressed Codex rollouts)
py -3 -c "import os, sys, venv; exe = sys.executable; print(sys.version, exe, os.path.isfile(os.path.join(os.path.dirname(exe), 'pythonw.exe')))"

# 3. .NET 10 SDK (required for -AppMode Source, including until a GitHub release v<VERSION> exists)
dotnet --list-sdks
```

If prerequisites are missing, install them and repeat the preflight checks above:

- **Python 3.12+ (recommended 3.14 for zstd support):**
  ```powershell
  winget install --id Python.Python.3.14 -e
  ```
  (Or `winget install --id Python.Python.3.12 -e` if 3.14 is unavailable.)
- **.NET 10 SDK (required for `-AppMode Source` and unreleased checkouts):**
  ```powershell
  winget install --id Microsoft.DotNet.SDK.10 -e
  ```

## 3. Install HQ Live Public Edition

Until a GitHub release `v<VERSION>` exists on the repository, install with `-AppMode Source` (requires the .NET 10 SDK):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -AppMode Source
```

Once a matching GitHub release `v<VERSION>` is published, you can omit `-AppMode Source` to use the default `-AppMode Auto` from the checkout root (no admin privileges required):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1
```

Inspect `$LASTEXITCODE` — it must be `0`.

### Common options

- **Default (`-AppMode Auto`):** Checks for `HQLivePublic-win-x64.zip` and its `.sha256` digest on GitHub Releases for tag `v<VERSION>`. If found, it verifies the SHA-256 checksum and archive integrity before extraction (failing closed on checksum or payload errors). If no release is found and the .NET 10 SDK is installed, it prints a clear message stating that it fell back to `-AppMode Source` because no release was found.
- **Force release ZIP only:**
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -AppMode Release
  ```
- **Force source build (required until a release `v<VERSION>` exists on the repository; requires .NET 10 SDK):**
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -AppMode Source
  ```
- **Custom local data directory (moves both the app and the collector task together):**
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -DataDir "$env:LOCALAPPDATA\HQLivePublic\data"
  ```
- **Explicit Python interpreter:**
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -PythonExe "C:\Path\To\python.exe"
  ```
- **Enable optional Claude Code status line integration (off by default; preserves any existing different `statusLine`):**
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install.ps1 -EnableStatusLine
  ```

## 4. Verify the installation

Read the generated manifest `%LOCALAPPDATA%\HQLivePublic\install.json`, run the installed `doctor --json` against the manifest's `data_dir`, and confirm the scheduled task and application executable exist:

```powershell
$manifest = Get-Content -LiteralPath (Join-Path $env:LOCALAPPDATA 'HQLivePublic\install.json') -Raw | ConvertFrom-Json
& $manifest.python_exe -I -m hqlive doctor --data $manifest.data_dir --json
if ($LASTEXITCODE -ne 0) { throw "doctor failed with exit code $LASTEXITCODE" }
Get-ScheduledTask -TaskName $manifest.task_name | Select-Object TaskName, State
Test-Path -LiteralPath $manifest.app_exe -PathType Leaf
Test-Path -LiteralPath $manifest.shortcut_path -PathType Leaf
```

Expect:
- `doctor --json` exits `0` with `"ok": true` (even if zero AI coding tools are installed yet).
- Task `HQLivePublic-Collector-<SID>` exists and is `Running`.
- `app_exe` (`%LOCALAPPDATA%\Programs\HQLivePublic\app\HQLivePublic.exe`) and `shortcut_path` (`HQ Live Public.lnk`) exist.

After a reboot or sign-out/sign-in, you can also run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-after-reboot.ps1
```

## 5. Re-run / repair

Re-running `.\scripts\install.ps1` without flags reuses the recorded `data_dir`, Python path, and status-line choice from `%LOCALAPPDATA%\HQLivePublic\install.json` while preserving user edits to `config.json`, `prices.json`, and app `settings.json`. If staging, checksum verification, or heartbeat verification fails, the previous working installation is restored automatically.

## 6. Uninstall

To remove the scheduled task, installed binaries, venv, Start menu shortcut, startup entry, and any installer-owned `statusLine` entry while **preserving** historical data, config, and preferences:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1
```

To also remove the default public-owned data directory (`%LOCALAPPDATA%\HQLivePublic\data`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1 -PurgeData
```

Running `uninstall.ps1` a second time is safe and exits `0`.
