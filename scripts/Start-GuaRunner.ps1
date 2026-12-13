# Ask the user separately before selecting Logon. Registration alone is not permission.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]{1,128}$')][string]$Project,
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Config,
    [ValidateSet('None', 'Once', 'Logon')][string]$Mode = 'None'
)
$ErrorActionPreference = 'Stop'
if ($Mode -eq 'None') { return }
$exe = Get-Item -LiteralPath $Cli
$file = Get-Item -LiteralPath $Config
if ($exe.Name -ne 'gua-qa.exe' -or $file.PSIsContainer) { throw 'Expected gua-qa.exe and a config file.' }
$settings = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
if ($settings.cloud.project -cne $Project) { throw 'Project mismatch.' }
$arguments = 'listen --config "' + $file.FullName + '"'
if ($Mode -eq 'Once') {
    $process = Start-Process -FilePath $exe.FullName -ArgumentList $arguments -WorkingDirectory $file.DirectoryName -WindowStyle Hidden -PassThru
    Write-Output "To stop this session: Stop-Process -Id $($process.Id)"
    return
}

$name = "Gua QA Runner - $Project"
if (Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq $name) {
    throw 'Existing task unchanged. Review the differences and ask the user before replacing it.'
}
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$action = New-ScheduledTaskAction -Execute $exe.FullName -Argument $arguments -WorkingDirectory $file.DirectoryName
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$options = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartInterval (New-TimeSpan -Minutes 1) -RestartCount 3 -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $name -TaskPath '\' -Action $action -Trigger $trigger -Principal $principal -Settings $options | Out-Null
Write-Output "Stop-ScheduledTask -TaskPath '\' -TaskName '$name'"
Write-Output "Unregister-ScheduledTask -TaskPath '\' -TaskName '$name'"
Start-ScheduledTask -TaskPath '\' -TaskName $name
