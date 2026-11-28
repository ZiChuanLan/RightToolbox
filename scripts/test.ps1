param([string]$ReportDirectory = "")
$ErrorActionPreference = 'Stop'
# 与 build.ps1 保持一致：CI 的 Platform=x64 会把产物推到 bin\x64\Release\。
if ($env:Platform) { Remove-Item Env:Platform -ErrorAction SilentlyContinue }
$root = Split-Path $PSScriptRoot -Parent
if (-not $ReportDirectory) { $ReportDirectory = Join-Path $root 'artifacts/reports' }
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
# 测试项目的 TFM 带 Windows SDK 契约版本，不能硬编码目录名（否则会跑到上一次遗留的旧二进制）。
$tfmDir = Get-ChildItem (Join-Path $root 'tests/RightToolbox.Tests/bin/Release') -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -like 'net10.0-windows*' } |
    Sort-Object { if ($_.Name -like 'net10.0-windows10*') { 0 } else { 1 } }, Name |
    Select-Object -First 1
if (-not $tfmDir) { throw 'Run scripts/build.ps1 first.' }
$tests = Join-Path $tfmDir.FullName 'RightToolbox.Tests.exe'
if (-not (Test-Path -LiteralPath $tests)) { throw 'Run scripts/build.ps1 first.' }
$log = Join-Path $ReportDirectory 'tests.log'
& $tests --root $root --report (Join-Path $ReportDirectory 'tests.xml') *> $log
$code = $LASTEXITCODE
Write-Host "Tests exit: $code; report: $ReportDirectory/tests.xml; log: $log"
exit $code
