<#
.SYNOPSIS
    生成 RightToolbox 安装包（Inno Setup 6）。
.DESCRIPTION
    默认生成在线版（约 5 MB，缺 .NET 10 桌面运行时时引导去官网下载）。
    加 -Offline 生成离线版（约 60 MB，内置运行时安装包，完全离线可用）。
.EXAMPLE
    ./scripts/build-installer.ps1
    ./scripts/build-installer.ps1 -Offline
    ./scripts/build-installer.ps1 -Version 1.2.0 -SkipBuild
#>
[CmdletBinding()]
param(
    [switch]$Offline,
    [string]$Version,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    # ---- 1. 找 ISCC ----
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 5\ISCC.exe'),
        (Join-Path $env:ProgramData 'chocolatey\bin\ISCC.exe')
    )
    $iscc = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $iscc) {
        $onPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($onPath) { $iscc = $onPath.Source }
    }
    if (-not $iscc) {
        throw "未找到 Inno Setup 6（ISCC.exe）。安装方式：winget install --id JRSoftware.InnoSetup -e  或从 https://jrsoftware.org/isdl.php 下载。"
    }
    Write-Host "ISCC: $iscc"

    # ---- 2. 先构建应用（除非显式跳过）----
    if (-not $SkipBuild) {
        & (Join-Path $PSScriptRoot 'build.ps1')
        if ($LASTEXITCODE -ne 0) { throw 'build.ps1 失败，安装包未生成。' }
    }
    if (-not (Test-Path 'artifacts/app/RightToolbox.exe')) {
        throw 'artifacts/app/RightToolbox.exe 不存在，请先运行 scripts/build.ps1。'
    }

    # ---- 3. 版本号：默认取 exe 的 FileVersion ----
    if (-not $Version) {
        $fileVersion = (Get-Item 'artifacts/app/RightToolbox.exe').VersionInfo.FileVersion
        $Version = ($fileVersion -split '\.')[0..2] -join '.'
    }
    Write-Host "VERSION: $Version"

    # ---- 4. 离线版：准备运行时安装包 ----
    $isccArgs = @("/DAppVersion=$Version")
    if ($Offline) {
        $cache = Join-Path $root 'installer/cache'
        New-Item -ItemType Directory -Path $cache -Force | Out-Null

        # 线上可用版本号：从 release index 里挑最新的 10.0.x 桌面运行时
        $runtimeFile = Join-Path $cache 'windowsdesktop-runtime-win-x64.exe'
        if (-not (Test-Path $runtimeFile)) {
            Write-Host '正在查询 .NET 10 桌面运行时的最新版本…'
            $index = Invoke-RestMethod 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json' -TimeoutSec 60
            $runtimeVersion = $index.releases[0].windowsdesktop.version
            $url = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/$runtimeVersion/windowsdesktop-runtime-$runtimeVersion-win-x64.exe"
            Write-Host "下载: $url"
            Invoke-WebRequest -Uri $url -OutFile $runtimeFile -TimeoutSec 900 -UseBasicParsing
        }
        $sizeMb = [math]::Round((Get-Item $runtimeFile).Length / 1MB, 1)
        Write-Host "RUNTIME: $runtimeFile ($sizeMb MB)"
        if ($sizeMb -lt 30) { throw "运行时安装包只有 $sizeMb MB，看起来下载不完整，请删除后重试。" }

        $isccArgs += '/DOffline'
        $isccArgs += "/DRuntimeFile=$runtimeFile"
    }

    # ---- 5. 编译 ----
    $isccArgs += 'installer/righttoolbox.iss'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $iscc @isccArgs
    if ($LASTEXITCODE -ne 0) { throw "ISCC 失败（exit $LASTEXITCODE）。" }

    # ---- 6. 结果 ----
    $pattern = if ($Offline) { 'RightToolbox-*-setup-offline.exe' } else { 'RightToolbox-*-setup.exe' }
    $setup = Get-ChildItem 'artifacts/dist/installer' -Filter $pattern -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $setup) { throw 'ISCC 报告成功但没有找到安装包输出。' }

    $hash = (Get-FileHash -LiteralPath $setup.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "{0}  {1:N1} MB  {2}s" -f $setup.FullName, ($setup.Length / 1MB), [int]$sw.Elapsed.TotalSeconds
    "sha256: $hash"
}
finally {
    Pop-Location
}
