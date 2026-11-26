param([string]$ReportDirectory = "")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $ReportDirectory) { $ReportDirectory = Join-Path $root 'artifacts/reports' }
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$tests = Join-Path $root 'tests/RightToolbox.Tests/bin/Release/net10.0-windows/RightToolbox.Tests.exe'
if (-not (Test-Path -LiteralPath $tests)) { throw 'Run scripts/build.ps1 first.' }
$log = Join-Path $ReportDirectory 'tests.log'
& $tests --root $root --report (Join-Path $ReportDirectory 'tests.xml') *> $log
$code = $LASTEXITCODE
Write-Host "Tests exit: $code; report: $ReportDirectory/tests.xml; log: $log"
exit $code
