[CmdletBinding()]
param(
    [ValidateScript({ -not [string]::IsNullOrWhiteSpace($_) })]
    [string]$Source = 'E:\HQ\live\dist\HQLive',
    [ValidateScript({ -not [string]::IsNullOrWhiteSpace($_) })]
    [string]$Target = (Join-Path $env:LOCALAPPDATA 'Programs\HQLive')
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$sourceItem = Get-Item -LiteralPath $Source -Force
if ($sourceItem -isnot [IO.DirectoryInfo] -or
    !(Test-Path -LiteralPath (Join-Path $sourceItem.FullName 'HQLive.exe') -PathType Leaf)) {
    throw "HQLive.exe is missing from $Source. Publish the app before installing it."
}
$sourcePath = $sourceItem.FullName.TrimEnd('\', '/')
$provider = $null
$drive = $null
$targetPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Target, [ref]$provider, [ref]$drive)
if ($provider.Name -ne 'FileSystem') {
    throw "The install target must be a file system path: $Target"
}
if ($targetPath.TrimEnd('\', '/') -eq [IO.Path]::GetPathRoot($targetPath).TrimEnd('\', '/')) {
    throw "The install target cannot be a drive or share root: $targetPath"
}
$targetPath = $targetPath.TrimEnd('\', '/')
$comparison = [StringComparison]::OrdinalIgnoreCase
if ("$sourcePath\".StartsWith("$targetPath\", $comparison) -or
    "$targetPath\".StartsWith("$sourcePath\", $comparison)) {
    throw 'The source and target directories must be separate and cannot contain one another.'
}
if (Test-Path -LiteralPath $targetPath) {
    $targetItem = Get-Item -LiteralPath $targetPath -Force
    if (!$targetItem.PSIsContainer -or ($targetItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "The install target must be an ordinary directory: $targetPath"
    }
}

Get-Process -Name HQLive -ErrorAction SilentlyContinue | Stop-Process -Force
& robocopy.exe $sourceItem.FullName $targetPath /MIR /XJ /R:2 /W:1
$copyExitCode = $LASTEXITCODE
if ($copyExitCode -ge 8) {
    throw "Robocopy failed with exit code $copyExitCode."
}

$exe = Join-Path $targetPath 'HQLive.exe'
$programs = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
New-Item -ItemType Directory -Path $programs -Force | Out-Null
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $programs 'HQ Live.lnk'))
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $targetPath
$shortcut.Description = 'Live view of AI agents on both laptops'
$shortcut.Save()

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if ((Test-Path -LiteralPath $runKey) -and ((Get-Item -LiteralPath $runKey).GetValueNames() -contains 'HQLive')) {
    Set-ItemProperty -LiteralPath $runKey -Name HQLive -Value ('"{0}" --minimized' -f $exe)
}
Write-Output "Installed HQ Live to $targetPath."
