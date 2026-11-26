
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$collector = Join-Path (Split-Path -Parent $PSScriptRoot) 'collector'
$remote = 'D:/HQ/live'
$create = "New-Item -ItemType Directory -Path '$remote/scripts' -Force | Out-Null"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($create))
& ssh -o BatchMode=yes worker "powershell.exe -NoProfile -NonInteractive -EncodedCommand $encoded"
if ($LASTEXITCODE -ne 0) { throw "Creating the worker data folder failed (exit $LASTEXITCODE)." }
& scp -B -o BatchMode=yes -r $collector "worker:$remote/"
if ($LASTEXITCODE -ne 0) { throw "Copying the collector failed (exit $LASTEXITCODE)." }
$installer = Join-Path $PSScriptRoot 'install-tasks-B.ps1'
& scp -B -o BatchMode=yes $installer "worker:$remote/scripts/install-tasks-B.ps1"
if ($LASTEXITCODE -ne 0) { throw "Copying the task installer failed (exit $LASTEXITCODE)." }
& ssh -o BatchMode=yes worker "powershell.exe -NoProfile -NonInteractive -File $remote/scripts/install-tasks-B.ps1"
if ($LASTEXITCODE -ne 0) { throw "Installing the worker task failed (exit $LASTEXITCODE)." }
