param([Parameter(Mandatory)][string]$Packages, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$packagesPath = (Resolve-Path -LiteralPath $Packages).Path
$root = [IO.Directory]::CreateTempSubdirectory('gua-phase1-')
$previousCache = $env:NUGET_PACKAGES
try {
    $env:NUGET_PACKAGES = Join-Path $root.FullName 'cache'
    $feed = $root.CreateSubdirectory('feed').FullName
    $ids = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'phase1-packages.txt')
    foreach ($id in $ids) { Copy-Item -LiteralPath (Join-Path $packagesPath "$id.$Version.nupkg") -Destination $feed }
    & "$PSScriptRoot/Test-ReportingPackages.ps1" -Source $feed -Version $Version
    $config = Join-Path $root.FullName 'NuGet.Config'
    $escapedFeed = [Security.SecurityElement]::Escape($feed)
    "<configuration><packageSources><clear/><add key='phase1' value='$escapedFeed'/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>" | Set-Content $config
    $project = $root.CreateSubdirectory('consumer').FullName
    Copy-Item "$PSScriptRoot/../tests/Phase1.Consumer/Phase1.Consumer.csproj", "$PSScriptRoot/../tests/Phase1.Consumer/Program.cs" $project
    $csproj = Join-Path $project 'Phase1.Consumer.csproj'
    dotnet restore $csproj --configfile $config "-p:Phase1Version=$Version"
    $assets = Get-Content -Raw (Join-Path $project 'obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    $expected = @($ids | Where-Object { $_ -ne 'Gua.QA.Cli' } | ForEach-Object { "$_/$Version" })
    if (Compare-Object $expected @($assets.libraries.Keys)) { throw 'Unexpected consumer dependency graph' }
    $exe = Get-Item (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    if ($exe.LinkTarget) { $exe = $exe.ResolveLinkTarget($true) }
    dotnet run --project $csproj -c Release --no-restore "-p:Phase1Version=$Version" -- $exe.FullName
    $tools = Join-Path $root.FullName 'tools'
    dotnet tool install Gua.QA.Cli --version $Version --configfile $config --tool-path $tools
    $tool = Join-Path $tools $(if ($IsWindows) { 'gua-qa.exe' } else { 'gua-qa' })
    # Test-Cli checks several expected nonzero exit codes itself.
    $PSNativeCommandUseErrorActionPreference = $false
    & "$PSScriptRoot/Test-Cli.ps1" -Tool $tool
    if ($LASTEXITCODE) { throw 'Installed CLI checks failed' }
} finally {
    $env:NUGET_PACKAGES = $previousCache
    $root.Delete($true)
}
