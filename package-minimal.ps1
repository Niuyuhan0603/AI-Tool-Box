<#
.SYNOPSIS
    AI-Tool-Box 最小自解压包（SFX）：Bandizip 最高压缩，不含 OCR 引擎与任何外部依赖库。

.DESCRIPTION
    1) 调用 publish.ps1 生成自包含（含 .NET 8 运行时）的发布目录；
    2) 复制到干净暂存目录，剔除日志/缓存/本机私有配置；
    3) 剔除全部外部依赖与 OCR：
         - Assets\LiteParse（lit.exe + *.traineddata）
         - 暂存目录中任何残留的 lit.exe / *.traineddata
         - FFmpeg、v2ray、llama.cpp 运行时、WebView2 安装器
    4) 调用本机 Bandizip（bz.exe），以最高压缩等级（-l:9）生成自解压 exe：
         Publish\AI-Tool-Box-<版本>-Minimal-Setup.exe

    双击 SFX 选择解压目录后运行 AI-Tool-Box.exe；FFmpeg / v2ray / llama.cpp /
    WebView2 由应用「设置 → 环境依赖 → 一键下载所有缺失依赖」联网获取。

    注意：本包不携带 lit.exe 与任何语言包，本地 OCR / PDF 文本提取不可用；
    lit.exe 无公网下载源，无法在应用内补装（需要 OCR 请使用完整离线包）。

.PARAMETER Version
    版本号，用于产物命名（默认 1.0.0）。
.PARAMETER SkipPublish
    跳过 publish，直接复用上一次的发布输出。
.PARAMETER NoSfx
    只生成暂存目录，不调用 Bandizip 压缩（用于调试）。
.PARAMETER IncludeVpnConfig
    把 Assets\VPN-config.json 一并打包（含本机 VPN 凭据，默认剔除）。

.EXAMPLE
    .\package-minimal.ps1
    .\package-minimal.ps1 -Version 1.1.0
    .\package-minimal.ps1 -SkipPublish -NoSfx
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [switch]$SkipPublish,
    [switch]$NoSfx,
    [switch]$IncludeVpnConfig
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

chcp 65001 | Out-Null
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repoRoot   = $PSScriptRoot
$exeName    = 'AI-Tool-Box'
$ridRoot    = Join-Path $repoRoot 'AI-Tool-Box\src\AI-Tool-Box\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64'
$publishDir = Join-Path $ridRoot 'publish'
$stageDir   = Join-Path $repoRoot ("dist\{0}-{1}-Minimal" -f $exeName, $Version)
$outDir     = Join-Path $repoRoot 'Publish'

function Write-Step([string]$msg) { Write-Host $msg -ForegroundColor Cyan }
function Write-Ok([string]$msg) { Write-Host $msg -ForegroundColor Green }
function Write-Warn([string]$msg) { Write-Host $msg -ForegroundColor Yellow }

function Find-Bandizip {
    @('C:\Program Files\Bandizip\bz.exe', 'C:\Program Files (x86)\Bandizip\bz.exe') |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}

function New-Sfx([string]$SourceDir, [string]$SfxPath, [string]$Bandizip) {
    if (Test-Path $SfxPath) { Remove-Item $SfxPath -Force }
    # -l:9 = 最高压缩等级；-fmt:exe = 自解压格式
    & $Bandizip c -y -aoa -r '-l:9' -fmt:exe $SfxPath $SourceDir | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $SfxPath)) {
        throw 'Bandizip 生成自解压文件失败'
    }
}

$start = Get-Date
Write-Host '========================================' -ForegroundColor Cyan
Write-Host (" AI-Tool-Box 最小自解压包  v{0}" -f $Version)
Write-Host ' 不含 lit.exe / 语言包 / 外部依赖；Bandizip 最高压缩生成 SFX'
Write-Host '========================================' -ForegroundColor Cyan

# ---------- 1) 发布 ----------
if (-not $SkipPublish) {
    Write-Step '[1/4] 发布（自包含）...'
    & powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot 'publish.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'publish.ps1 失败' }
}
else {
    Write-Step '[1/4] 跳过发布，复用已有输出'
}

$exe = Join-Path $publishDir "$exeName.exe"
if (-not (Test-Path $exe)) { throw "找不到发布产物：$exe" }

# ---------- 2) 暂存 ----------
Write-Step '[2/4] 生成干净暂存目录...'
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

# ---------- 3) 剔除 OCR 与可联网获取的依赖 ----------
Write-Step '[3/4] 剔除 OCR 引擎、语言包与可在线获取的依赖...'
$assets = Join-Path $stageDir 'Assets'

$removed = New-Object System.Collections.Generic.List[string]
function Remove-Relative([string]$Relative) {
    $path = Join-Path $assets $Relative
    if (Test-Path $path) {
        Remove-Item $path -Recurse -Force
        $script:removed.Add($Relative)
        Write-Host ("  已剔除：Assets\{0}" -f $Relative) -ForegroundColor DarkGray
    }
}

Remove-Relative 'LiteParse'
Remove-Relative 'ffmpeg.exe'
Remove-Relative 'ffprobe.exe'
Remove-Relative 'v2ray'
Remove-Relative 'mtmd'
Remove-Relative 'WebView2'

# 兜底：清除暂存目录中任何位置的 lit.exe / *.traineddata
$ocrLeftovers = @(Get-ChildItem $stageDir -Recurse -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ieq 'lit.exe' -or $_.Extension -ieq '.traineddata' })
foreach ($file in $ocrLeftovers) {
    Remove-Item $file.FullName -Force
}
if ($ocrLeftovers.Count -gt 0) {
    Write-Host ("  已剔除：lit.exe / *.traineddata 共 {0} 个文件" -f $ocrLeftovers.Count) -ForegroundColor DarkGray
}
$removed.Add('lit.exe / *.traineddata（全部）')

# 清理可能残留的空 LiteParse 目录
$liteDir = Join-Path $assets 'LiteParse'
if (Test-Path $liteDir) { Remove-Item $liteDir -Recurse -Force }

# ---------- 包内说明 ----------
$readme = @"
AI-Tool-Box 最小自解压包 v$Version
==================================

本包只包含程序本体与 .NET 8 运行时（自包含），不包含 OCR 引擎与任何外部依赖。

未打包、需联网获取的依赖：
  - FFmpeg                （音视频转换）
  - v2ray 核心            （VPN）
  - llama.cpp 运行时      （本地 AI / 多模态 OCR）
  - WebView2 Runtime      （系统组件；缺失时应用会调用官方在线安装器）

未打包且无法在线补装：
  - LiteParse2.0（lit.exe + *.traineddata）
    lit.exe 无公网下载源，本地 OCR / PDF 文本提取不可用；
    需要 OCR 请改用完整离线包，或由开发者从仓库 LiteParse2.0 目录复制到 Assets\LiteParse。

使用步骤：
  1. 双击本自解压 exe，选择解压目录。
  2. 运行解压目录下的 AI-Tool-Box.exe（首次启动会请求管理员权限）。
  3. 打开「设置 → 环境依赖」。
  4. 点击「一键下载所有缺失依赖」，等待各项变为「已就绪」。

可选组件：
  - 本地 GGUF 模型：放入 %USERPROFILE%\.ollama\models 或设置中的模型目录。
  - BetterOffice（Office ⇄ HTML 高保真转换）：
      源码：https://github.com/openooxml/betteroffice
      文档：https://docs.betteroffice.dev/docs/javascript
      国内镜像：
        npm config set registry https://registry.npmmirror.com
        pnpm add @betteroffice/docx @betteroffice/pptx @betteroffice/xlsx
"@
Set-Content -Path (Join-Path $stageDir '使用前必读-依赖说明.txt') -Value $readme -Encoding UTF8

# ---------- 4) Bandizip 自解压 ----------
Write-Step '[4/4] 使用 Bandizip 生成自解压文件（最高压缩）...'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$sfxOut = Join-Path $outDir ("{0}-{1}-Minimal-Setup.exe" -f $exeName, $Version)

if (-not $NoSfx) {
    $bz = Find-Bandizip
    if (-not $bz) {
        throw '未找到 Bandizip（bz.exe）。请安装 Bandizip 后重试，或使用 -NoSfx 仅生成暂存目录。'
    }
    New-Sfx $stageDir $sfxOut $bz
}

$totalMB = [Math]::Round(((Get-ChildItem $stageDir -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
$fileCount = @(Get-ChildItem $stageDir -Recurse -File).Count

Write-Host '----------------------------------------' -ForegroundColor Cyan
Write-Host (" 暂存目录 : {0}" -f $stageDir)
Write-Host (" 内容     : {0} 个文件 / {1} MB" -f $fileCount, $totalMB)
Write-Host (" 已剔除   : {0}" -f (($removed | Select-Object -Unique) -join '、'))
if (-not $NoSfx) {
    Write-Host (" 自解压   : {0} ({1} MB)" -f $sfxOut, [Math]::Round((Get-Item $sfxOut).Length / 1MB, 1))
}
Write-Host (" 耗时     : {0:mm\:ss}" -f ((Get-Date) - $start))
Write-Ok '[OK] 最小自解压包已生成。'
exit 0
