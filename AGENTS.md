# Agent Setup Runbook — HQ Live Public Edition

This runbook lets any coding agent install, verify, repair, or uninstall **HQ Live Public Edition** for the current Windows x64 user account using only this repository.

## 1. Clone and enter the checkout

Clone the default `main` branch from the supplied repository URL into a user-writable local folder (never inside `%LOCALAPPDATA%\Programs\HQLivePublic` or the data folder) and verify the active branch:

```powershell
$checkout = Join-Path $env:USERPROFILE 'src\hq-live'
$repoUrl = 'PASTE_THE_SUPPLIED_REPOSITORY_URL_HERE'
git clone --branch main $repoUrl $checkout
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

## Find the user's agent data

Before installing, run the source report from the checkout as the Windows user who will run HQ Live. Use the intended data folder if installing with `-DataDir`. The report prints paths, counts, and diagnostics. Keep transcript text and credential files out of your report.

```powershell
$selectedData = Join-Path $env:LOCALAPPDATA 'HQLivePublic\data'
Push-Location .\collector
try {
    $sourceJson = py -3 -m hqlive sources --data $selectedData --json
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the source report. Check config.json.' }
    $report = ($sourceJson -join "`n") | ConvertFrom-Json
    foreach ($tool in 'claude','claude_desktop','codex','opencode') {
        $result = $report.sources.$tool
        Write-Output "$tool ($($result.status)): $($result.path)"
        $result.candidates |
            Select-Object origin,status,session_count,newest_at,path,decision,detail |
            Format-List
    }
} finally {
    Pop-Location
}
```

| Source | Candidate data and override |
| --- | --- |
| Claude Code | `%USERPROFILE%\.claude` or `CLAUDE_CONFIG_DIR`. Check `projects\<project>\*.jsonl` and `projects\<project>\<session>\subagents\agent-*.jsonl`. PID sidecars under `sessions` augment run status. Set `claude_home` to the directory containing `projects`. |
| Claude Desktop Code | Check `%LOCALAPPDATA%\Claude-Data`, local and roaming `Claude` data, and matching `Claude_*` / `Anthropic*Claude*` directories in `%LOCALAPPDATA%\Packages`. The resolver checks the package root, `LocalState`, `RoamingState`, and `LocalCache\Local` and `LocalCache\Roaming`, including `Claude-Data` and `Claude` subdirectories. Set `claude_desktop_data` to the parent of the account folders. `<account>\claude-code-sessions\<org>\<workspace>\local_*.json` enriches matching Claude Code runs. `plan-usage-history.json` supplies optional quota readings. |
| Codex CLI and desktop | Native Windows Codex and the desktop agent share `%USERPROFILE%\.codex` by default. Check `CODEX_HOME` for a custom home. The resolver also checks local and roaming `Codex` and `OpenAI.Codex_*` or `OpenAI.CodexPrimaryRuntime.*` / `OpenAI.CodexPrimaryRuntime_*` directories under `%LOCALAPPDATA%\Packages` and `%LOCALAPPDATA%\OpenAI`. A usable home contains `sessions\YYYY\MM\DD\rollout-*.jsonl` or `archived_sessions\rollout-*.jsonl`, including `.jsonl.zst` on Python 3.14+. `session_index.jsonl` supplies titles. Set `codex_home` to the directory containing the rollout folders. |
| OpenCode | Check `%USERPROFILE%\.local\share\opencode\opencode.db` and `opencode-<channel>.db`. `XDG_DATA_HOME` changes the root above `opencode`. `OPENCODE_DB` accepts an absolute file or a name relative to the data directory. Channel builds can use separate files. Set `OPENCODE_DISABLE_CHANNEL_DB=1` to select the shared DB on applicable builds. Set `opencode_db` to a SQLite file. Compatible schemas use `session` / `message` or `session_v2` / `session_message`. Legacy `storage\session` JSON requires OpenCode's SQLite migration. |

Use explicit `config.json` paths first, then tool environment variables, then known defaults. Explicit paths and direct environment overrides (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`, `OPENCODE_DB`, `OPENCODE_DISABLE_CHANNEL_DB`) take precedence even when empty or invalid, so typos are visible. For unpinned locations, an available DB under `XDG_DATA_HOME` takes precedence over the profile default, and a populated default wins over an empty one. HQ Live selects one data location per source. With multiple populated stores, choose the one the user wants monitored. For tools run inside WSL, specify the Linux path as a readable Windows UNC path, such as `\\wsl.localhost\<distro>\home\<user>\.codex`. Check access from the scheduled task.

To override a location, add the appropriate key to the existing `$selectedData\config.json`, for example `"codex_home": "D:\\AgentData\\Codex"`. You can also set an environment variable in the installer shell, for example `$env:CODEX_HOME = 'D:\AgentData\Codex'`. `init` writes resolved paths under `discovered_paths` and retains environment selections for the scheduled task. To clear a saved environment selection, remove that source from `discovered_paths` and unset the environment variable. Restart the collector after changing a path.

| Status | What to tell the user |
| --- | --- |
| `found` | Report the selected path, session count, newest timestamp and first-pass run count. File-based sources use modification times. |
| `empty` | The location exists. Ask the user to run a local coding task with that tool, then rerun discovery. |
| `not_installed` | No data path was found. If the user uses this tool, ask which Windows or WSL profile and data home it uses. |
| `unreadable` | Give the path, error and hint. Check access, file format, database version or Python 3.14+ for compressed Codex rollouts. |
| `disabled` | The source is turned off in config. A setting such as `"sources": {"codex": false}` disables it. |

After installation, run `& $manifest.python_exe -I -m hqlive sources --data $manifest.data_dir` for candidate decisions and `doctor --json` for the selected sources, hints, and collector heartbeat. Report the per-source table to the user. **Stop and ask the user before proceeding when a source they use is missing, empty, or unreadable.** Installer exit code **20** covers no found source, an unreadable source, or first-pass source errors. `-AllowNoSources` continues with warnings when the user wants to proceed. A found source with zero first-pass runs shows a warning, such as when sessions are outside the history window or Desktop metadata has no matching transcript.

Ordinary ChatGPT chats are account history. HQ Live has no supported local ChatGPT chat source for the Windows app or MSIX package. OpenAI provides an account export for eligible users. ChatGPT's coding agent is Codex, and its local rollouts are covered above. [ChatGPT history and data export](https://help.openai.com/en/articles/7260999-exporting-your-chatgpt-history-and-data) ? [Windows desktop app and Codex home](https://learn.chatgpt.com/docs/windows/windows-app#share-config-auth-and-sessions-with-wsl)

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
- `doctor --json` exits `0` with `"ok": true` when output is healthy and enabled sources are readable. A healthy install allowed with `-AllowNoSources` can still have zero installed tools.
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
