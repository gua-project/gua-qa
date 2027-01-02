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
    # Short forms must work from the installed package without prompting in CI.
    $previousCi = $env:CI
    Push-Location -LiteralPath $dir.CreateSubdirectory('short').FullName
    try {
        $env:CI = 'true'
        $exe = Join-Path $config.productRoot $config.profiles.desktop.source.entryPoint
        Check 0 @('init', $exe, '--game-arg', '--version')
        Check 0 @('validate')
        Check 0 @('run')
        Check 0 @('profile', 'add', 'desktop', 'process')
        Check 2 @('run')
        Check 0 @('profile', 'default', 'desktop')
        Check 0 @('run')
        $summary = (& $Tool status) -join [Environment]::NewLine
        if ($LASTEXITCODE -ne 0 -or $summary -notmatch '\* desktop' -or $summary -notmatch 'Last run\s+desktop\s+passed') {
            throw "Unexpected status: $summary"
        }
        Check 0 @('run', 'smoke')
        Check 0 @('profile', 'add', 'screen', 'visual', '--adapter', $exe, '--baseline', 'title',
            '--environment', 'test', '--width', '640', '--height', '360')
        Check 0 @('cloud', 'enable', 'screen', '--project', 'fixture', '--runner-id', 'runner')
        Check 2 @('baseline', 'review')
        if (!(Test-Json -Json (Get-Content -Raw gua-qa.json) -Schema $schema)) { throw 'Generated config schema mismatch' }
        $generated = Get-Content -Raw gua-qa.json | ConvertFrom-Json
        $generated.profiles.desktop.source.sha256 = '0' * 64
        $generated | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath gua-qa.json
        Check 3 @('run')
        Check 2 @('profile', 'refresh')
        Check 0 @('profile', 'refresh', '--reviewed-sha256', (Get-FileHash -LiteralPath $exe).Hash)
        Check 0 @('run')
    } finally {
        $env:CI = $previousCi
        Pop-Location
    }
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

    # A failed offline Playtest still imports successfully. Preview cannot authorize its own delivery.
    $id = [guid]::NewGuid().ToString('N')
    $from = $dir.CreateSubdirectory($id).FullName
    $cause = @{ reason = 'FailureCondition'; origin = 'Condition'; phase = 'Execution' }
    $identity = @{ scenarioId = 'choice'; definitionVersion = 'v1'; scenarioSha256 = 'a' * 64
        environmentSha256 = 'b' * 64; buildId = 'sha256-' + $profile.source.sha256.ToLowerInvariant() }
    $documents = @{
        run = @{ identity = $identity; startedAt = '2026-01-01T00:00:00Z'; objective = 'private' }
        primary = @{ result = @{ status = 'Failed'; cause = $cause; exitCode = 1 } }
        completion = @{ postProcessing = @() }
        result = $cause + @{ kind = 'result'; schemaVersion = 1; status = 'Failed'
            postProcessing = @{ complete = $true; reasons = @() }; finishedAt = '2026-01-01T00:00:01Z' }
    }
    foreach ($name in $documents.Keys) {
        $doc = $documents[$name]
        $doc.runId = $id
        if ($name -ne 'result') {
            $doc.kind = 'playtest' + $name.Substring(0,1).ToUpperInvariant() + $name.Substring(1) + 'Storage'
            $doc.storageVersion = 1
        }
        $doc | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $from "$name.json") -Encoding utf8NoBOM
    }
    $profile.test = @{ type = 'playtest'; executable = $Tool }
    Save
    Check 0 @('playtest', 'import', '--config', $file, '--profile', 'desktop', '--from', $from, '--os', 'Other')
    $profile.output = 'cloud'
    $config.cloud = @{ origin = 'https://cloud.example'; project = 'fixture'; runnerId = 'runner' }
    Save
    $preview = & $Tool playtest preview --config $file --run $id --connection ready
    $review = $preview | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $review.approvedForSharing -or $review.reviewedForSecrets -or
        $review.summary.result.status -ne 'Failed' -or $review.summary.cli.exitCode -ne 1 -or
        $review.artifacts.Count -ne 0 -or $preview -match 'private') { throw 'Unexpected Playtest review' }
    $permission = Join-Path $dir.FullName 'preview.json'
    $preview | Set-Content -LiteralPath $permission
    Check 3 @('playtest', 'send', '--config', $file, '--run', $id, '--approval', $permission)
    if (Test-Path -LiteralPath (Join-Path $config.stateDirectory 'summary-outbox')) { throw 'Unapproved summary queued' }
    $profile.test = $uiTest
    $profile.output = 'local'
    $profile.source.sha256 = '0' * 64
    Save
    Check 3 $run
    $config.schemaVersion = 2
    Save
    Check 2 $run
} finally { $dir.Delete($true) }
exit 0
