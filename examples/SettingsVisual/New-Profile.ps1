param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$Godot,
    [Parameter(Mandatory)][string]$GuaAddon,
    [ValidateRange(1024, 65535)][int]$Port = 18765,
    [switch]$Components
)
$ErrorActionPreference = 'Stop'
$editor = Get-Item -LiteralPath $Godot
$addon = Get-Item -LiteralPath $GuaAddon
$adapter = Get-Item -LiteralPath "$PSScriptRoot/bin/Release/net10.0/SettingsVisual.dll"
$folder = [IO.Directory]::CreateDirectory($Directory).FullName
$game = Join-Path $folder 'Game'
$config = Join-Path $folder 'gua-qa.json'
if ((Test-Path $game) -or (Test-Path $config)) { throw "Use a new sample directory." }
Copy-Item -LiteralPath "$PSScriptRoot/Game" -Destination $game -Recurse
New-Item -ItemType Directory -Path "$game/addons" | Out-Null
Copy-Item -LiteralPath $addon.FullName -Destination "$game/addons/gua" -Recurse
# Register the native extension before the first editor scan so Godot loads it at startup.
New-Item -ItemType Directory -Path "$game/.godot" | Out-Null
'res://addons/gua/gua.gdextension' | Set-Content "$game/.godot/extension_list.cfg" -Encoding ascii
& $editor.FullName --headless --path $game --import | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Godot import failed ($LASTEXITCODE)." }
$checkpoints = @(@{ id = 'title' }, @{ id = 'settings-open' })
if ($Components) {
    $checkpoints += @(
        @{ id = 'menu'; target = @{ id = 'settings-menu'; state = 'open'; width = 480; height = 240 } },
        @{ id = 'start'; target = @{ id = 'start-game'; state = 'normal'; width = 160; height = 40 } },
        @{ id = 'confirm'; target = @{ id = 'confirm'; state = 'disabled'; width = 160; height = 40 } }
    )
}
$checkpoints += @{ id = 'pause-menu' }
$profile = @{
    schemaVersion = 1
    productRoot = $editor.DirectoryName
    stateDirectory = Join-Path $folder 'state'
    profiles = @{ desktop = @{
        source = @{ provider = 'existing'; productPath = $editor.Name; entryPoint = $editor.Name; sha256 = (Get-FileHash $editor.FullName).Hash }
        deviceId = [guid]::NewGuid().ToString()
        gameArguments = @('--path', $game, '--', "$Port")
        test = @{ type = 'visual'; executable = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
            arguments = @($adapter.FullName, "$Port")
            scenario = @{ checkpoints = $checkpoints; environment = "$([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)-$([Environment]::OSVersion.Platform)-gl"; width = 640; height = 360 } }
        output = 'local'
    } }
}
if ($Components) { $profile.profiles.desktop.gameArguments += '--components' }
$profile | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $config -Encoding utf8
Write-Output $config
