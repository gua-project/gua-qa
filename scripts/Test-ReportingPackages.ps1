param(
    [Parameter(Mandatory)][string]$Version,
    [string]$Source = 'https://api.nuget.org/v3/index.json'
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = [IO.Directory]::CreateTempSubdirectory('gua-reporting-')
$previousCache = $env:NUGET_PACKAGES
try {
    $env:NUGET_PACKAGES = Join-Path $root.FullName 'cache'
    $project = Join-Path $root.FullName 'Consumer.csproj'
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <DefineConstants Condition="'$Version' != '1.0.1'">REPORTING_WITH_PROGRESS</DefineConstants>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Gua.Reporting.Cloud" Version="[$Version]" />
  </ItemGroup>
</Project>
"@ | Set-Content $project
    Copy-Item "$PSScriptRoot/../tests/Reporting.Consumer.cs" (Join-Path $root.FullName 'Program.cs')
    dotnet restore $project --source $Source --no-http-cache
    $assets = Get-Content -Raw (Join-Path $root.FullName 'obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    $expected = @("Gua.Reporting.Cloud/$Version", "Gua.Reporting/$Version", "Gua.Cloud.Client/$Version")
    if (Compare-Object $expected @($assets.libraries.Keys)) { throw 'Unexpected Reporting dependency graph' }
    dotnet run --project $project -c Release --no-restore
} finally {
    $env:NUGET_PACKAGES = $previousCache
    $root.Delete($true)
}
