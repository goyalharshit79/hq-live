
[CmdletBinding()]
param([string]$Data = 'E:\HQ\live')

$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\install-tasks-B.ps1" -Machine A -Data $Data
