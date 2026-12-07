<#
.SYNOPSIS
    AI-Tool-Box 完整离线包：打包运行时与全部可自动获取的依赖库。

.DESCRIPTION
    1) 调用 publish.ps1 生成自包含（含 .NET 8 运行时）的发布目录；
    2) 复制到干净暂存目录，剔除日志/缓存/本机私有配置；
    3) 联网下载并放入包内：
         - FFmpeg            -> Assets\ffmpeg.exe / ffprobe.exe
         - v2ray 核心         -> Assets\v2ray\v2ray.exe（发布目录已有则跳过）
         - llama.cpp 运行时   -> Assets\mtmd\llama-server.exe / llama-mtmd-cli.exe 等
         - WebView2 离线安装器 -> Assets\WebView2\MicrosoftEdgeWebView2RuntimeInstallerX64.exe
       （LiteParse2.0 / lit.exe + tessdata 由工程构建自动随包）
    4) 生成 AI-Tool-Box-<版本>-Full.zip。

    解压后双击 AI-Tool-Box.exe 即可使用；仅 WebView2 需要首次运行包内离线安装器
    （应用「设置 → 环境依赖 → WebView2」也会优先调用包内安装器）。

.PARAMETER Version
    版本号，用于产物命名（默认 1.0.0）。
.PARAMETER SkipPublish
    跳过 publish，直接复用上一次的发布输出。
.PARAMETER NoZip
    只生成暂存目录，不压缩。
.PARAMETER IncludeVpnConfig
    把 Assets\VPN-config.json 一并打包（含本机 VPN 凭据，默认剔除）。

.EXAMPLE
    .\package-full.ps1
    .\package-full.ps1 -Version 1.1.0
    .\package-full.ps1 -SkipPublish -NoZip
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [switch]$SkipPublish,
    [switch]$NoZip,
    [switch]$IncludeVpnConfig
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch { }

chcp 65001 | Out-Null
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repoRoot   = $PSScriptRoot
$exeName    = 'AI-Tool-Box'
$ridRoot    = Join-Path $repoRoot 'AI-Tool-Box\src\AI-Tool-Box\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64'
$publishDir = Join-Path $ridRoot 'publish'
$stageDir   = Join-Path $repoRoot ("dist\{0}-{1}-Full" -f $exeName, $Version)
$outDir     = Join-Path $repoRoot 'Publish'
$tempRoot   = Join-Path $env:TEMP ("aitoolbox-full-" + [Guid]::NewGuid().ToString('N'))

$failed = New-Object System.Collections.Generic.List[string]

function Write-Step([string]$msg) { Write-Host $msg -ForegroundColor Cyan }
function Write-Ok([string]$msg) { Write-Host $msg -ForegroundColor Green }
function Write-Warn([string]$msg) { Write-Host $msg -ForegroundColor Yellow }
function Write-Err([string]$msg) { Write-Host $msg -ForegroundColor Red }

function Invoke-Step([string]$Name, [scriptblock]$Block) {
    try {
        & $Block
    }
    catch {
        $script:failed.Add($Name)
        Write-Err ("  [失败] {0}：{1}" -f $Name, $_.Exception.Message)
    }
}

function Download-File([string]$Url, [string]$Dest) {
    $dir = Split-Path -Parent $Dest
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }

    # GitHub 源追加国内加速镜像，官方失败时自动切换
    $candidates = @($Url)
    if ($Url -match 'github(usercontent)?\.com') {
        $candidates += ('https://ghproxy.net/' + $Url)
        $candidates += ('https://ghfast.top/' + $Url)
    }

    foreach ($candidate in $candidates) {
        Write-Host ("  下载：{0}" -f $candidate) -ForegroundColor DarkGray
        for ($i = 1; $i -le 2; $i++) {
            try {
                Invoke-WebRequest -Uri $candidate -OutFile $Dest -UseBasicParsing -TimeoutSec 1800 `
                    -Headers @{ 'User-Agent' = 'Mozilla/5.0 AI-Tool-Box-Packager' }
                if ((Test-Path $Dest) -and (Get-Item $Dest).Length -gt 0) {
                    $mb = [Math]::Round((Get-Item $Dest).Length / 1MB, 1)
                    Write-Host ("  完成：{0} MB" -f $mb) -ForegroundColor DarkGray
                    return
                }
                throw '下载结果为空'
            }
            catch {
                if (Test-Path $Dest) { Remove-Item $Dest -Force -ErrorAction SilentlyContinue }
                if ($i -eq 2) {
                    Write-Warn ("  该源失败：{0}" -f $_.Exception.Message)
                }
                else {
                    Start-Sleep -Seconds 2
                }
            }
        }
    }
    throw ("所有下载源均失败：{0}" -f $Url)
}

function Expand-ZipTo([string]$Zip, [string]$Dest) {
    if (Test-Path $Dest) { Remove-Item $Dest -Recurse -Force }
    New-Item -ItemType Directory -Path $Dest -Force | Out-Null
    Expand-Archive -Path $Zip -DestinationPath $Dest -Force
}

function Find-Bandizip {
    @('C:\Program Files\Bandizip\bz.exe', 'C:\Program Files (x86)\Bandizip\bz.exe') |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}

function New-Zip([string]$SourceDir, [string]$ZipPath) {
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    $bz = Find-Bandizip
    if ($bz) {
        & $bz c -y -aoa -r '-l:9' -fmt:zip $ZipPath $SourceDir | Out-Null
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path $ZipPath)) { throw 'Bandizip 压缩失败' }
    }
    else {
        Write-Warn '  未找到 Bandizip，改用 Compress-Archive（较慢，建议安装 Bandizip）…'
        Compress-Archive -Path (Join-Path $SourceDir '*') -DestinationPath $ZipPath -CompressionLevel Optimal -Force
    }
}

function Get-LlamaCppZipUrl {
    $fallback = 'https://github.com/ggml-org/llama.cpp/releases/download/b13024/llama-b13024-bin-win-vulkan-x64.zip'
    try {
        $headers = @{ 'User-Agent' = 'AI-Tool-Box-Packager'; 'Accept' = 'application/vnd.github+json' }
        # "latest" 可能只是 nightly 标记（无二进制），遍历最近发布找带 Windows x64 资产的版本
        $releases = Invoke-RestMethod -Uri 'https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=50' `
            -Headers $headers -TimeoutSec 120
        foreach ($release in @($releases)) {
            $assets = @($release.assets | Where-Object {
                $_.name -match '^llama-' -and $_.name -match '\.zip$' -and
                $_.name -match 'win' -and $_.name -match 'x64' -and $_.name -match 'bin'
            })
            if ($assets.Count -eq 0) { continue }
            $pick = $assets | Where-Object { $_.name -match 'vulkan' } | Select-Object -First 1
            if (-not $pick) { $pick = $assets | Where-Object { $_.name -match 'cpu' } | Select-Object -First 1 }
            if (-not $pick) { $pick = $assets | Select-Object -First 1 }
            Write-Host ("  选择：{0}（{1}）" -f $pick.name, $release.tag_name) -ForegroundColor DarkGray
            return $pick.browser_download_url
        }
        Write-Warn '  未在最近发布中找到 Windows x64 包，使用内置兜底版本。'
    }
    catch {
        Write-Warn ("  查询 llama.cpp 发布失败，使用内置兜底版本：{0}" -f $_.Exception.Message)
    }
    return $fallback
}

$start = Get-Date
Write-Host '========================================' -ForegroundColor Cyan
Write-Host (" AI-Tool-Box 完整离线包  v{0}" -f $Version)
Write-Host ' 含：.NET 运行时 + OCR 引擎 + FFmpeg + v2ray + llama.cpp + WebView2 安装器'
Write-Host '========================================' -ForegroundColor Cyan

try {
    # ---------- 1) 发布 ----------
    if (-not $SkipPublish) {
        Write-Step '[1/5] 发布（自包含）...'
        & powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot 'publish.ps1')
        if ($LASTEXITCODE -ne 0) { throw 'publish.ps1 失败' }
    }
    else {
        Write-Step '[1/5] 跳过发布，复用已有输出'
    }

    $exe = Join-Path $publishDir "$exeName.exe"
    if (-not (Test-Path $exe)) { throw "找不到发布产物：$exe" }

    # ---------- 2) 暂存 ----------
    Write-Step '[2/5] 生成干净暂存目录...'
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    $excludeDirs = @('logs', "$exeName.exe.WebView2", 'EBWebView', '.screenshots', 'Crashpad')
    $excludeFiles = @(
        '*.pdb', '*.log', '*.binlog', '*.bak', '*.tmp', '*.user', '*.suo',
        'app_settings.json', 'ai_assist_settings.json', 'music_favorites.json',
        'novel_settings.json', 'wrongbook.json', 'usage.json', 'answer_share.json'
    )
    if (-not $IncludeVpnConfig) { $excludeFiles += 'VPN-config.json' }

    $roboArgs = @($publishDir, $stageDir, '/E', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', '/XD') +
        $excludeDirs + @('/XF') + $excludeFiles
    & robocopy @roboArgs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw ("robocopy 失败（exit {0}）" -f $LASTEXITCODE) }

    $assets = Join-Path $stageDir 'Assets'
    New-Item -ItemType Directory -Path $assets -Force | Out-Null
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

    # ---------- 3) 下载依赖 ----------
    Write-Step '[3/5] 下载并放入依赖库...'

    Invoke-Step 'FFmpeg' {
        $target = Join-Path $assets 'ffmpeg.exe'
        if (Test-Path $target) { Write-Host '  FFmpeg：已存在，跳过' -ForegroundColor DarkGray; return }
        $zip = Join-Path $tempRoot 'ffmpeg.zip'
        $sources = @(
            'https://github.com/BtbN/FFmpeg-Builds/releases/latest/download/ffmpeg-master-latest-win64-gpl.zip',
            'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip'
        )
        $downloaded = $false
        foreach ($src in $sources) {
            try { Download-File $src $zip; $downloaded = $true; break }
            catch { Write-Warn ("  FFmpeg 源不可用，切换下一个：{0}" -f $_.Exception.Message) }
        }
        if (-not $downloaded) { throw 'FFmpeg 所有下载源均失败' }
        $tmp = Join-Path $tempRoot 'ffmpeg'
        Expand-ZipTo $zip $tmp
        $ff = Get-ChildItem $tmp -Recurse -Filter 'ffmpeg.exe' -File | Select-Object -First 1
        if (-not $ff) { throw '压缩包中缺少 ffmpeg.exe' }
        Copy-Item $ff.FullName $target -Force
        $fp = Get-ChildItem $tmp -Recurse -Filter 'ffprobe.exe' -File | Select-Object -First 1
        if ($fp) { Copy-Item $fp.FullName (Join-Path $assets 'ffprobe.exe') -Force }
        Write-Ok '  FFmpeg：已放入 Assets\ffmpeg.exe'
    }

    Invoke-Step 'v2ray' {
        $dir = Join-Path $assets 'v2ray'
        $target = Join-Path $dir 'v2ray.exe'
        if (Test-Path $target) { Write-Host '  v2ray：已存在，跳过' -ForegroundColor DarkGray; return }
        $zip = Join-Path $tempRoot 'v2ray.zip'
        Download-File 'https://github.com/v2fly/v2ray-core/releases/latest/download/v2ray-windows-64.zip' $zip
        $tmp = Join-Path $tempRoot 'v2ray'
        Expand-ZipTo $zip $tmp
        $exeFile = Get-ChildItem $tmp -Recurse -Filter 'v2ray.exe' -File | Select-Object -First 1
        if (-not $exeFile) { throw '压缩包中缺少 v2ray.exe' }
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Copy-Item $exeFile.FullName $target -Force
        Write-Ok '  v2ray：已放入 Assets\v2ray\v2ray.exe'
    }

    Invoke-Step 'llama.cpp 运行时' {
        $dir = Join-Path $assets 'mtmd'
        if (Test-Path (Join-Path $dir 'llama-server.exe')) {
            Write-Host '  llama.cpp：已存在，跳过' -ForegroundColor DarkGray
            return
        }
        $url = Get-LlamaCppZipUrl
        $zip = Join-Path $tempRoot 'llama.zip'
        Download-File $url $zip
        $tmp = Join-Path $tempRoot 'llama'
        Expand-ZipTo $zip $tmp
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Get-ChildItem $tmp -Recurse -File |
            Where-Object { $_.Extension -in '.exe', '.dll' } |
            ForEach-Object { Copy-Item $_.FullName (Join-Path $dir $_.Name) -Force }
        if (-not (Test-Path (Join-Path $dir 'llama-server.exe'))) { throw '压缩包中缺少 llama-server.exe' }
        Write-Ok '  llama.cpp：已放入 Assets\mtmd（llama-server / llama-mtmd-cli）'
    }

    Invoke-Step 'WebView2 离线安装器' {
        $dir = Join-Path $assets 'WebView2'
        $target = Join-Path $dir 'MicrosoftEdgeWebView2RuntimeInstallerX64.exe'
        if (Test-Path $target) { Write-Host '  WebView2：已存在，跳过' -ForegroundColor DarkGray; return }
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Download-File 'https://go.microsoft.com/fwlink/p/?LinkId=2124701' $target
        Write-Ok '  WebView2：已放入 Assets\WebView2 离线安装器'
    }

    # ---------- 4) 包内说明 ----------
    $readme = @"
AI-Tool-Box 完整离线包 v$Version
================================

无需联网即可使用以下组件：
  - .NET 8 运行时（自包含，已内置）
  - LiteParse2.0（lit.exe + traineddata）   Assets\LiteParse
  - FFmpeg                                  Assets\ffmpeg.exe
  - v2ray 核心                              Assets\v2ray\v2ray.exe
  - llama.cpp 运行时                        Assets\mtmd\llama-server.exe / llama-mtmd-cli.exe

首次使用：
  1. 双击 AI-Tool-Box.exe（首次启动会请求管理员权限）。
  2. 如系统未安装 WebView2 Runtime，请运行：
     Assets\WebView2\MicrosoftEdgeWebView2RuntimeInstallerX64.exe
     （应用「设置 → 环境依赖 → WebView2」也会优先调用该安装器）
  3. 打开「设置 → 环境依赖」点击「重新检测」，确认各项均为「已就绪」。

可选组件（需自行准备）：
  - 本地 GGUF 模型：放入 %USERPROFILE%\.ollama\models 或设置中的模型目录；
    多模态 OCR 需在同一目录放置 mmproj*.gguf。
  - BetterOffice 资源包（Office ⇄ HTML 高保真转换）：
      源码/发布：https://github.com/openooxml/betteroffice
      文档：https://docs.betteroffice.dev/docs/javascript
      国内镜像安装：
        npm config set registry https://registry.npmmirror.com
        pnpm add @betteroffice/docx @betteroffice/pptx @betteroffice/xlsx
      将 index.html 与自定义 betteroffice.js（暴露 window.BetterOffice.convertToHtml /
      convertFromHtml）放入 Assets\betteroffice。
"@
    Set-Content -Path (Join-Path $stageDir '使用前必读-依赖说明.txt') -Value $readme -Encoding UTF8

    # ---------- 5) 压缩 ----------
    Write-Step '[5/5] 压缩...'
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    $zipOut = Join-Path $outDir ("{0}-{1}-Full.zip" -f $exeName, $Version)
    if (-not $NoZip) { New-Zip $stageDir $zipOut }

    $totalMB = [Math]::Round(((Get-ChildItem $stageDir -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
    $fileCount = @(Get-ChildItem $stageDir -Recurse -File).Count

    Write-Host '----------------------------------------' -ForegroundColor Cyan
    Write-Host (" 暂存目录 : {0}" -f $stageDir)
    Write-Host (" 内容     : {0} 个文件 / {1} MB" -f $fileCount, $totalMB)
    if (-not $NoZip) {
        Write-Host (" 压缩包   : {0} ({1} MB)" -f $zipOut, [Math]::Round((Get-Item $zipOut).Length / 1MB, 1))
    }
    Write-Host (" 耗时     : {0:mm\:ss}" -f ((Get-Date) - $start))

    if ($failed.Count -gt 0) {
        Write-Err ("[WARN] 以下依赖未能打包：{0}" -f ($failed -join '、'))
        Write-Warn '       可重试，或改用最小版本让应用在目标机联网下载。'
        exit 1
    }

    Write-Ok '[OK] 完整离线包已生成。'
    exit 0
}
finally {
    if (Test-Path $tempRoot) { Remove-Item $tempRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
