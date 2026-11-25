
[CmdletBinding()]
param(
    [ValidateSet('A', 'B')][string]$Machine = 'B',
    [string]$Data = 'D:\HQ\live'
)

$ErrorActionPreference = 'Stop'
$pythonw = $null
if (Get-Command py -ErrorAction SilentlyContinue) {
    try {
        $python = & py -3 -c 'import sys; print(sys.executable)' 2>$null
        if ($LASTEXITCODE -eq 0 -and $python) {
            $pythonw = Join-Path (Split-Path -Parent $python) 'pythonw.exe'
        }
    }
    catch {
        $pythonw = $null
    }
}
if (!$pythonw -or !(Test-Path -LiteralPath $pythonw -PathType Leaf)) {
    $pythonw = & where.exe pythonw.exe 2>$null | Select-Object -First 1
}
if (!$pythonw -or !(Test-Path -LiteralPath $pythonw -PathType Leaf)) {
    throw 'pythonw.exe was unavailable.'
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$user = $identity.Name
$name = "HQLive-Collector-$Machine"
$workdir = Join-Path $Data 'collector'
$arguments = "-m hqlive run --machine $Machine --data ""$Data"""
if (!(Test-Path -LiteralPath (Join-Path $workdir 'hqlive\__main__.py') -PathType Leaf)) {
    throw "Collector package is missing from $workdir."
}
try {
    $action = New-ScheduledTaskAction -Execute $pythonw -Argument $arguments -WorkingDirectory $workdir
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
    $trigger.Delay = 'PT30S'
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
    $settingsArgs = @{
        RestartInterval = New-TimeSpan -Minutes 1
        RestartCount = 999
        ExecutionTimeLimit = [TimeSpan]::Zero
        StartWhenAvailable = $true
        AllowStartIfOnBatteries = $true
        DontStopIfGoingOnBatteries = $true
        MultipleInstances = 'IgnoreNew'
    }
    $registration = @{
        TaskName = $name
        Action = $action
        Trigger = $trigger
        Principal = $principal
        Settings = New-ScheduledTaskSettingsSet @settingsArgs
        Force = $true
    }
    Register-ScheduledTask @registration | Out-Null
    Write-Output "Registered $name for $user."
}
catch {
    if ($Machine -ne 'B') { throw }
    Write-Warning 'Register-ScheduledTask failed. Trying schtasks with the same task definition.'
    # XML preserves working directory and restart settings in the fallback.
    $xmlPath = [IO.Path]::GetTempFileName()
    try {
        $sid = $identity.User.Value
        $xmlPython = [Security.SecurityElement]::Escape($pythonw)
        $xmlArguments = [Security.SecurityElement]::Escape($arguments)
        $xmlWorkdir = [Security.SecurityElement]::Escape($workdir)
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
  <Actions Context="Collector"><Exec><Command>$xmlPython</Command><Arguments>$xmlArguments</Arguments><WorkingDirectory>$xmlWorkdir</WorkingDirectory></Exec></Actions>
</Task>
"@ | Set-Content -LiteralPath $xmlPath -Encoding Unicode
        & schtasks.exe /Create /TN $name /XML $xmlPath /F
        if ($LASTEXITCODE -ne 0) { throw "schtasks failed to register $name (exit $LASTEXITCODE)." }
    }
    finally {
        Remove-Item -LiteralPath $xmlPath -ErrorAction SilentlyContinue
    }
}
