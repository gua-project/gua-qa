# Exercises the Release build against a local, in-process Gua.Testing host.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$dir = [IO.Directory]::CreateTempSubdirectory('gua-qa-ui-')
try {
    $assembly = "$PSScriptRoot/../examples/Gua.UiTests/bin/Release/net10.0/Gua.UiTests.dll"
    $cli = "$PSScriptRoot/../src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll"
    $config = & "$PSScriptRoot/../examples/New-LocalProfile.ps1" -Directory $dir.FullName -UiTestAssembly $assembly
    $schema = (dotnet $cli schema) -join [Environment]::NewLine
    if (!(Test-Json -Json (Get-Content -Raw $config) -Schema $schema)) { throw 'Invalid UI assembly profile' }
    dotnet $cli run --config $config --profile desktop
    $trx = @(Get-ChildItem $dir.FullName -Recurse -Filter ui.trx)
    if ($trx.Count -ne 1) { throw 'Expected one UI test report' }
    $envelope = Get-Content -Raw (Join-Path $trx[0].DirectoryName 'envelope.json') | ConvertFrom-Json
    $artifact = $envelope.artifacts[0]
    if ($envelope.testType -ne 'ui' -or $envelope.status -ne 'passed' -or $artifact.runId -ne $envelope.runId -or
        $artifact.path -ne 'ui.trx' -or $artifact.sha256 -ne (Get-FileHash $trx[0].FullName).Hash) { throw 'Invalid UI envelope' }
    Push-Location $dir.FullName
    try {
        dotnet $cli run --ui-project "$PSScriptRoot/../examples/Gua.UiTests"
        $quickResults = @(Get-ChildItem artifacts/gua-qa/runs -Recurse -Filter result.json)
        if ($quickResults.Count -ne 1) { throw 'Expected one local UI project result' }
        $result = Get-Content -Raw $quickResults[0].FullName | ConvertFrom-Json
        if ($result.testType -ne 'ui' -or $result.exitCode -ne 0 -or
            !(Test-Path (Join-Path $quickResults[0].DirectoryName 'ui.trx'))) { throw 'Invalid UI project result' }
        dotnet $cli run "$PSScriptRoot/../examples/Gua.UiTests"
        if (@(Get-ChildItem artifacts/gua-qa/runs -Recurse -Filter result.json).Count -ne 2) {
            throw 'The positional project path should run the UI project independently of gua-qa.json'
        }
    } finally { Pop-Location }
} finally { $dir.Delete($true) }
