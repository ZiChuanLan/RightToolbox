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
# GitHub CI 里 ilammy/msvc-dev-cmd 会导出 Platform=x64，MSBuild 会把它当成项目平台，
# 全部输出变成 bin\x64\Release\<tfm>\，后面按 bin\Release\<tfm> 复制产物就找不到目录。
# 清掉它，让本地与 CI 的输出布局保持一致（native 构建用 cmake -A x64 显式指定平台，不受影响）。
if ($env:Platform) { Remove-Item Env:Platform -ErrorAction SilentlyContinue }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install .NET 10 SDK first.' }
foreach ($project in @('src/RightToolbox.App/RightToolbox.App.csproj','src/RightToolbox.Worker/RightToolbox.Worker.csproj','examples/SelectionInfo/SelectionInfo.csproj','tests/PluginFixture/PluginFixture.csproj','tests/RightToolbox.Tests/RightToolbox.Tests.csproj')) {
    Run-Step "Build $project" { dotnet build $project -c Release --nologo }
}
if (-not $SkipNative) {
    if (-not (Get-Command cmake -ErrorAction SilentlyContinue)) { throw 'Install CMake and a Windows x64 C++ toolchain, or use -SkipNative for host-only development.' }
    # 优先 MSVC：GitHub windows-latest 的 PATH 里同时有 g++，但常缺 mingw32-make，
    # 只按 g++ 猜生成器会让 cmake --build 在 CI 上失败。
    $hasMsvc = $null -ne (Get-Command cl.exe -ErrorAction SilentlyContinue)
    $hasMingw = ($null -ne (Get-Command g++ -ErrorAction SilentlyContinue)) -and ($null -ne (Get-Command mingw32-make -ErrorAction SilentlyContinue))
    if ($hasMsvc) {
        Run-Step 'Configure native bridge (MSVC x64)' { cmake -S native/ShellBridge -B artifacts/native-msvc -A x64 }
        $native = 'artifacts/native-msvc'
    } elseif ($hasMingw) {
        Run-Step 'Configure native bridge (MinGW x64)' { cmake -S native/ShellBridge -B artifacts/native -G 'MinGW Makefiles' -DCMAKE_BUILD_TYPE=Release }
        $native = 'artifacts/native'
    } else {
        throw '需要 MSVC（cl.exe）或 MinGW（g++ + mingw32-make）；也可用 -SkipNative 只构建宿主。'
    }
    Run-Step 'Build native bridge' { cmake --build $native --config Release --parallel 2 }
}
$app = Join-Path $root 'artifacts/app'
New-Item -ItemType Directory -Path $app -Force | Out-Null
# App 的 TFM 会带 Windows SDK 契约版本，不能硬编码目录名。
# 输出目录直接用 MSBuild 的 TargetDir：TFM 会随 Windows SDK 契约版本变化，猜目录在干净检出上不可靠。
function Get-TargetDir([string]$Project) {
    $dir = (& dotnet msbuild $Project -getProperty:TargetDir -p:Configuration=Release 2>&1 | Select-Object -Last 1)
    if ($LASTEXITCODE -ne 0 -or -not $dir) { throw "无法取得 $Project 的输出目录，请先构建它。" }
    return $dir.Trim()
}
$appBin = Get-TargetDir 'src/RightToolbox.App/RightToolbox.App.csproj'
Copy-Item -Path (Join-Path $appBin '*') -Destination $app -Recurse -Force
$worker = Join-Path $app 'worker'
New-Item -ItemType Directory -Path $worker -Force | Out-Null
# Worker 的 TFM 带 Windows SDK 契约版本（Media Foundation 需要），不能硬编码目录名。
$workerBin = Get-TargetDir 'src/RightToolbox.Worker/RightToolbox.Worker.csproj'
Copy-Item -Path (Join-Path $workerBin '*') -Destination $worker -Recurse -Force
Copy-Item -Path 'plugins' -Destination $app -Recurse -Force
if (-not $SkipNative) {
    $dll = if (Test-Path 'artifacts/native/RightToolbox.ShellBridge.dll') { 'artifacts/native/RightToolbox.ShellBridge.dll' } else { 'artifacts/native-msvc/Release/RightToolbox.ShellBridge.dll' }
    try {
        Copy-Item -LiteralPath $dll -Destination $app -Force
    }
    catch [System.IO.IOException] {
        # explorer.exe 常驻加载右键菜单 DLL：已启用菜单时这个文件会被锁住，无法覆盖。
        Write-Host '无法覆盖 artifacts/app/RightToolbox.ShellBridge.dll：资源管理器正加载右键菜单 DLL。' -ForegroundColor Yellow
        Write-Host '请在 设置 → 安装/更新右键菜单 中卸载菜单，或重启资源管理器（Stop-Process -Name explorer -Force; Start-Process explorer）后重试；' -ForegroundColor Yellow
        Write-Host '本次跳过复制，artifacts/app 里仍是上一次的 DLL。' -ForegroundColor Yellow
    }
}
$sample = Join-Path $root 'artifacts/example-plugin'
New-Item -ItemType Directory -Path $sample -Force | Out-Null
$exampleTfm = Get-ChildItem 'examples/SelectionInfo/bin/Release' -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'net10.0-windows*' -or $_.Name -eq 'net10.0' } |
    Sort-Object { if ($_.Name -like 'net10.0-windows10*') { 0 } elseif ($_.Name -eq 'net10.0') { 2 } else { 1 } }, Name |
    Select-Object -First 1
if (-not $exampleTfm) { throw '示例插件构建输出目录未找到，请先构建 examples/SelectionInfo。' }
Copy-Item -Path (Join-Path $exampleTfm.FullName '*') -Destination $sample -Recurse -Force
Copy-Item -LiteralPath 'examples/SelectionInfo/plugin.json' -Destination $sample -Force
Copy-Item -LiteralPath 'LICENSE','THIRD_PARTY.md' -Destination $app -Force
Write-Host "Ready: $app/RightToolbox.exe"
Write-Host "Log: $log"
