[CmdletBinding()]
param(
    [ValidateScript({ -not [string]::IsNullOrWhiteSpace($_) })]
    [string]$Target = (Join-Path $env:LOCALAPPDATA 'Programs\HQLive')
)

$ErrorActionPreference = 'Stop'

$provider = $null
$drive = $null
$targetPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Target, [ref]$provider, [ref]$drive)
if ($provider.Name -ne 'FileSystem') {
    throw "The uninstall target must be a file system path: $Target"
}
if ($targetPath.TrimEnd('\', '/') -eq [IO.Path]::GetPathRoot($targetPath).TrimEnd('\', '/')) {
    throw "The uninstall target cannot be a drive or share root: $targetPath"
}
$targetPath = $targetPath.TrimEnd('\', '/')
$targetExists = Test-Path -LiteralPath $targetPath
if ($targetExists) {
    $targetItem = Get-Item -LiteralPath $targetPath -Force
    if (!$targetItem.PSIsContainer -or ($targetItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "The uninstall target must be an ordinary directory: $targetPath"
    }
}

Get-Process -Name HQLive -ErrorAction SilentlyContinue | Stop-Process -Force
$shortcut = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\HQ Live.lnk'
if (Test-Path -LiteralPath $shortcut) {
    Remove-Item -LiteralPath $shortcut -Force
}

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if ((Test-Path -LiteralPath $runKey) -and ((Get-Item -LiteralPath $runKey).GetValueNames() -contains 'HQLive')) {
    Remove-ItemProperty -LiteralPath $runKey -Name HQLive
}
if ($targetExists) {
    Remove-Item -LiteralPath $targetPath -Recurse -Force
}
Write-Output 'Uninstalled HQ Live for the current user.'
