# Creates a local-only gua-qa.json for the installed .NET host. No game or Cloud account is required.
param([Parameter(Mandatory)][string]$Directory, [string]$UiTestAssembly)
$ErrorActionPreference = 'Stop'
$folder = [IO.Directory]::CreateDirectory($Directory).FullName
$path = Join-Path $folder 'gua-qa.json'
$exe = Get-Item -LiteralPath (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
if ($exe.LinkTarget) { $exe = $exe.ResolveLinkTarget($true) }
$config = @{
    schemaVersion = 1
    productRoot = $exe.DirectoryName
    stateDirectory = Join-Path $folder 'state'
    profiles = @{
        desktop = @{
            deviceId = [guid]::NewGuid().ToString()
            source = @{ provider = 'existing'; productPath = $exe.Name; entryPoint = $exe.Name; sha256 = (Get-FileHash -LiteralPath $exe.FullName).Hash }
            gameArguments = @('--list-sdks')
            test = @{ type = 'process' }
            output = 'local'
        }
    }
}
if ($UiTestAssembly) {
    $assembly = Get-Item -LiteralPath $UiTestAssembly -ErrorAction Stop
    $config.profiles.desktop.test = @{ type = 'ui'; assembly = $assembly.FullName }
}
$file = [IO.File]::Open($path, [IO.FileMode]::CreateNew)
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($config | ConvertTo-Json -Depth 10))
    $file.Write($bytes, 0, $bytes.Length)
} finally { $file.Dispose() }
Write-Output $path
