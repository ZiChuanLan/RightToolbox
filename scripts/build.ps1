param([string]$ReportDirectory = "", [switch]$SkipNative)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
if (-not $ReportDirectory) { $ReportDirectory = Join-Path $root 'artifacts/reports' }
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$log = Join-Path $ReportDirectory 'build.log'
function Run-Step([string]$Label, [scriptblock]$Command) {
    Write-Host $Label
    $Label | Out-File -LiteralPath $log -Append -Encoding utf8
    & $Command *>> $log
    if ($LASTEXITCODE -ne 0) { throw "$Label failed ($LASTEXITCODE). Log: $log" }
}
'RightToolbox build' | Out-File -LiteralPath $log -Encoding utf8
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install .NET 10 SDK first.' }
foreach ($project in @('src/RightToolbox.App/RightToolbox.App.csproj','src/RightToolbox.Worker/RightToolbox.Worker.csproj','examples/SelectionInfo/SelectionInfo.csproj','tests/PluginFixture/PluginFixture.csproj','tests/RightToolbox.Tests/RightToolbox.Tests.csproj')) {
    Run-Step "Build $project" { dotnet build $project -c Release --nologo }
}
if (-not $SkipNative) {
    if (-not (Get-Command cmake -ErrorAction SilentlyContinue)) { throw 'Install CMake and a Windows x64 C++ toolchain, or use -SkipNative for host-only development.' }
    if (Get-Command g++ -ErrorAction SilentlyContinue) {
        Run-Step 'Configure native bridge (MinGW x64)' { cmake -S native/ShellBridge -B artifacts/native -G 'MinGW Makefiles' -DCMAKE_BUILD_TYPE=Release }
    } else {
        Run-Step 'Configure native bridge (MSVC x64)' { cmake -S native/ShellBridge -B artifacts/native-msvc -A x64 }
    }
    $native = if (Get-Command g++ -ErrorAction SilentlyContinue) { 'artifacts/native' } else { 'artifacts/native-msvc' }
    Run-Step 'Build native bridge' { cmake --build $native --config Release --parallel 2 }
}
$app = Join-Path $root 'artifacts/app'
New-Item -ItemType Directory -Path $app -Force | Out-Null
Copy-Item -Path 'src/RightToolbox.App/bin/Release/net10.0-windows/*' -Destination $app -Recurse -Force
$worker = Join-Path $app 'worker'
New-Item -ItemType Directory -Path $worker -Force | Out-Null
Copy-Item -Path 'src/RightToolbox.Worker/bin/Release/net10.0-windows/*' -Destination $worker -Recurse -Force
Copy-Item -Path 'plugins' -Destination $app -Recurse -Force
if (-not $SkipNative) {
    $dll = if (Test-Path 'artifacts/native/RightToolbox.ShellBridge.dll') { 'artifacts/native/RightToolbox.ShellBridge.dll' } else { 'artifacts/native-msvc/Release/RightToolbox.ShellBridge.dll' }
    Copy-Item -LiteralPath $dll -Destination $app -Force
}
$sample = Join-Path $root 'artifacts/example-plugin'
New-Item -ItemType Directory -Path $sample -Force | Out-Null
Copy-Item -Path 'examples/SelectionInfo/bin/Release/net10.0/*' -Destination $sample -Recurse -Force
Copy-Item -LiteralPath 'examples/SelectionInfo/plugin.json' -Destination $sample -Force
Copy-Item -LiteralPath 'LICENSE','THIRD_PARTY.md' -Destination $app -Force
Write-Host "Ready: $app/RightToolbox.exe"
Write-Host "Log: $log"
