# No real processes or scheduled tasks are created by this test.
$ErrorActionPreference = 'Stop'
$events = [Collections.Generic.List[string]]::new()
function Get-Item { [pscustomobject]@{ Name='gua-qa.exe'; FullName='C:\Gua QA\file'; DirectoryName='C:\Gua QA' } }
function Get-Content { '{"cloud":{"project":"demo"}}' }
function Start-Process { $events.Add('once'); [pscustomobject]@{Id=42} }
function Get-ScheduledTask { if ($existing) { [pscustomobject]@{TaskName='Gua QA Runner - demo'} } }
function New-ScheduledTaskAction { $events.Add("action $args"); 'action' }
function New-ScheduledTaskTrigger { $events.Add("trigger $args"); 'trigger' }
function New-ScheduledTaskPrincipal { $events.Add("principal $args"); 'principal' }
function New-ScheduledTaskSettingsSet { $events.Add("settings $args"); 'settings' }
function Register-ScheduledTask { $events.Add('register') }
function Start-ScheduledTask { $events.Add('start') }
$scriptPath = Join-Path $PSScriptRoot 'Start-GuaRunner.ps1'
$params = @{Project='demo'; Cli='cli'; Config='config'}
& $scriptPath @params
& $scriptPath @params -Mode None
if ($events.Count) { throw 'Unexpected action without permission.' }
& $scriptPath @params -Mode Once
if ("$events" -ne 'once') { throw 'Unexpected persistent action.' }
$events.Clear()
$existing = $true
try { & $scriptPath @params -Mode Logon; throw 'Expected refusal.' }
catch { if ($_.Exception.Message -notlike 'Existing task unchanged*') { throw } }
if ($events.Count) { throw 'Existing task changed.' }
$existing = $false
& $scriptPath @params -Mode Logon
foreach ($part in @('listen --config "C:\Gua QA\file"', '-AtLogOn','Interactive -RunLevel Limited','-ExecutionTimeLimit 00:00:00','-RestartInterval 00:01:00 -RestartCount 3','IgnoreNew','register start')) {
    if (!("$events").Contains($part)) { throw "Missing $part in $events" }
}
