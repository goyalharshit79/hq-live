
[CmdletBinding()]
param([ValidateSet('A', 'B')][string]$Machine)

$ErrorActionPreference = 'Stop'
$machines = if ($Machine) { @($Machine) } else { @('A', 'B') }
foreach ($item in $machines) {
    $name = "HQLive-Collector-$item"
    if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName $name -Confirm:$false
        Write-Output "Unregistered $name."
    }
}
