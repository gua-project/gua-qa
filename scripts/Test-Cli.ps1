# Exercises the installed tool in a temporary directory. No Cloud credentials or external services are used.
param([Parameter(Mandatory)][string]$Tool)
$ErrorActionPreference = 'Stop'
$Tool = (Resolve-Path -LiteralPath $Tool).Path
$dir = [IO.Directory]::CreateTempSubdirectory('gua-qa-cli-')
function Check([int]$Expected, [string[]]$Arguments) {
    & $Tool @Arguments
    if ($LASTEXITCODE -ne $Expected) { throw "Expected exit $Expected, got $LASTEXITCODE ($Arguments)" }
}
try {
    $file = & "$PSScriptRoot/../examples/New-LocalProfile.ps1" -Directory $dir.FullName
    $config = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json -AsHashtable
    function Save { $config | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $file }
    $validate = @('validate', '--config', $file)
    $run = @('run', '--config', $file, '--profile', 'desktop')
    Check 0 $validate
    Check 0 $run
    $results = @(Get-ChildItem -LiteralPath $config.stateDirectory -Recurse -Filter result.json)
    if ($results.Count -ne 1) { throw 'Expected one local result' }
    $result = Get-Content -Raw $results[0].FullName | ConvertFrom-Json
    if ($result.exitCode -ne 0 -or $result.sha256 -ne $config.profiles.desktop.source.sha256) { throw 'Unexpected result' }
    $schema = (& $Tool schema) -join [Environment]::NewLine
    if (($schema | ConvertFrom-Json).properties.schemaVersion.const -ne 1) { throw 'Invalid embedded schema' }
    if (!(Test-Json -Json (Get-Content -Raw $file) -Schema $schema)) { throw 'Example does not match the embedded schema' }
    $profile = $config.profiles.desktop
    $existing = $profile.source
    $git = @{ repository = $dir.FullName; trustedRef = 'refs/heads/main'; commitSha = 'a' * 40 }
    foreach ($provider in @(
        ($git + @{ provider = 'godot'; editor = $Tool; preset = 'Windows Desktop' }),
        ($git + @{ provider = 'unity'; editor = $Tool; target = 'windows64' }),
        ($git + @{ provider = 'custom'; registryFile = $file; commandId = 'build' }),
        @{ provider = 'ci'; archive = 'https://ci.example/game.zip'; archiveSha256 = 'b' * 64; entryPoint = 'game' }
    )) {
        $profile.source = $provider
        Save
        if (!(Test-Json -Json (Get-Content -Raw $file) -Schema $schema)) { throw 'Provider schema mismatch' }
        Check 0 $validate
    }
    $profile.source = $existing
    $script = Join-Path $dir.FullName 'fixture adapter.ps1'
    @'
param([string]$Value)
if ($Value -cne 'spaces & pipes |' -or !$env:GUA_QA_PROCESS_ID -or !$env:GUA_QA_RUN_ID) { exit 32 }
Set-Content -LiteralPath details.txt -NoNewline -Value 'private UI details'
$artifact = @{ runId = $env:GUA_QA_RUN_ID; kind = 'ui-tree'; path = 'details.txt'
    bytes = (Get-Item details.txt).Length; sha256 = (Get-FileHash details.txt).Hash }
ConvertTo-Json -InputObject @($artifact) | Set-Content artifacts.json
exit 7
'@ | Set-Content -LiteralPath $script
    $profile.test = @{ type = 'ui'; executable = (Get-Process -Id $PID).Path; arguments = @('-NoProfile','-File',$script,'spaces & pipes |') }
    Save
    Check 1 $run
    $runs = @(Get-ChildItem -LiteralPath $config.stateDirectory -Recurse -Filter result.json | ForEach-Object { Get-Content -Raw $_.FullName | ConvertFrom-Json })
    if (7 -notin $runs.exitCode) { throw 'Adapter exit code was lost' }
    $uiRun = $runs | Where-Object exitCode -eq 7
    $runDir = Join-Path $config.stateDirectory "runs/$($uiRun.runId)"
    $envelope = Get-Content -Raw (Join-Path $runDir 'envelope.json') | ConvertFrom-Json
    $transfer = Get-Content -Raw (Join-Path $runDir 'transfer.json') | ConvertFrom-Json
    if ($envelope.runId -ne $uiRun.runId -or $envelope.status -ne 'failed' -or $envelope.exitCode -ne 7 -or
        $envelope.artifacts[0].path -ne 'details.txt' -or $envelope.environment.deviceId -ne $profile.deviceId -or
        $transfer.status -ne 'LocalOnly') { throw 'Local UI report does not match the adapter result' }
    $uiTest = $profile.test
    $profile.test = @{ type = 'visual'; executable = (Get-Process -Id $PID).Path; arguments = @('-NoProfile','-Command','exit 0')
        scenario = @{ environment = 'test'; width = 640; height = 360; checkpoints = @(@{id='title'}, @{id='settings'}) } }
    Save
    if (!(Test-Json -Json (Get-Content -Raw $file) -Schema $schema)) { throw 'Invalid visual scenario schema' }
    Check 0 $validate
    Check 1 $run  # A zero adapter exit with omitted checkpoints must still fail the Run.
    $profile.test.scenario.checkpoints[1].id = 'TITLE'
    Save
    Check 2 $validate
    $profile.test = $uiTest
    $profile.timeoutSeconds = 1
    'Start-Sleep -Seconds 30' | Set-Content -LiteralPath $script
    Save
    Check 5 $run
    if (@(Get-ChildItem -LiteralPath (Join-Path $config.stateDirectory 'devices') -Filter '*.lock').Count -ne 0) {
        throw 'Timeout left a device reserved'
    }
    $profile.timeoutSeconds = 30
    $profile.output = 'cloud'
    Save
    Check 2 $validate
    $profile.output = 'local'
    $profile.source.sha256 = '0' * 64
    Save
    Check 3 $run
    $config.schemaVersion = 2
    Save
    Check 2 $run
} finally { $dir.Delete($true) }
exit 0
