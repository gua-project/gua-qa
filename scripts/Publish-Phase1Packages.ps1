param([Parameter(Mandatory)][string]$Packages, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

# NuGet.org adds a repository signature. Compare the README, manifest and all shipped lib/tool files
# when resuming a partial release, before treating an existing version as this release.
function Get-Payload($Path) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        foreach ($entry in ($archive.Entries | Sort-Object FullName)) {
            if ($entry.FullName -match '(^README\.md$|^[^/]+\.nuspec$|^(?:lib|tools)/.+[^/]$)') {
                $stream = $entry.Open()
                try { "$($entry.FullName) $([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)))" }
                finally { $stream.Dispose() }
            }
        }
    } finally { $archive.Dispose() }
}

foreach ($id in Get-Content (Join-Path $PSScriptRoot 'phase1-packages.txt')) {
    $path = (Get-Item -LiteralPath (Join-Path $Packages "$id.$Version.nupkg")).FullName
    $name = $id.ToLowerInvariant()
    $url = "https://api.nuget.org/v3-flatcontainer/$name/$Version/$name.$Version.nupkg".ToLowerInvariant()
    $remote = New-TemporaryFile
    try {
        $response = Invoke-WebRequest $url -OutFile $remote.FullName -PassThru -SkipHttpErrorCheck
        if ($response.StatusCode -eq 404) {
            dotnet nuget push $path --source https://api.nuget.org/v3/index.json --api-key $env:NUGET_API_KEY
            # Indexing is asynchronous. Verify the consumer-visible bytes before advancing.
            $limit = [DateTimeOffset]::UtcNow.AddMinutes(10)
            do {
                Start-Sleep -Seconds 10
                $response = Invoke-WebRequest $url -OutFile $remote.FullName -PassThru -SkipHttpErrorCheck
            } while ($response.StatusCode -eq 404 -and [DateTimeOffset]::UtcNow -lt $limit)
        }
        if ($response.StatusCode -eq 200) {
            if (Compare-Object @(Get-Payload $path) @(Get-Payload $remote.FullName) -CaseSensitive) {
                throw "A different $id $Version is already published."
            }
            Write-Output "$id $Version is available from NuGet.org with matching payload."
        } else { throw "NuGet lookup for $id returned HTTP $($response.StatusCode)." }
    } finally { $remote.Delete() }
}
