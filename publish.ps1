#requires -Version 5.1
<#
.SYNOPSIS
    一键发布 NTFSHardLinkDedup。

.DESCRIPTION
    默认发布 Release / 当前架构 / 非自包含单文件 exe 到项目根目录的 publish 文件夹。
    直接双击或执行 .\publish.ps1 即可。
    需要可独立运行、目标机器无需 .NET 运行时的版本：
        .\publish.ps1 -SelfContained
    需要传统的多文件输出：
        .\publish.ps1 -MultiFile

.PARAMETER Configuration
    Debug 或 Release，默认 Release。

.PARAMETER Runtime
    目标 RID，默认根据当前进程架构自动选择 win-x64 / win-arm64 / win-x86。

.PARAMETER Output
    输出目录，默认 <项目根>\publish。

.PARAMETER SelfContained
    发布为自包含版本（目标机器无需安装 .NET 运行时）。

.PARAMETER SingleFile
    发布为单文件 exe，默认开启。显式关闭可使用 -SingleFile:$false。

.PARAMETER MultiFile
    发布为传统多文件输出（覆盖默认的单文件模式）。

.PARAMETER NoClean
    不先清空输出目录。

.PARAMETER NoRestore
    跳过 restore（仅在已确认依赖已还原时使用）。

.EXAMPLE
    .\publish.ps1

.EXAMPLE
    .\publish.ps1 -SelfContained

.EXAMPLE
    .\publish.ps1 -MultiFile

.EXAMPLE
    .\publish.ps1 -Runtime win-arm64 -Configuration Debug
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Runtime = '',

    [string]$Output = '',

    [switch]$SelfContained,

    [switch]$SingleFile = $true,

    [switch]$MultiFile,

    [switch]$NoClean,

    [switch]$NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

try
{
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
}
catch
{
}

function Write-Step([string]$Message)
{
    Write-Host "==> $Message" -ForegroundColor Cyan
}

$projectRoot = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($projectRoot))
{
    $projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
}

$projectFile = Join-Path $projectRoot 'NTFSHardLinkDedup\NTFSHardLinkDedup.csproj'
if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf))
{
    throw "找不到项目文件：$projectFile"
}

if ([string]::IsNullOrWhiteSpace($Output))
{
    $Output = Join-Path $projectRoot 'publish'
}

$outputDir = [System.IO.Path]::GetFullPath($Output)
$rootDir = [System.IO.Path]::GetFullPath($projectRoot)
$separator = [System.IO.Path]::DirectorySeparatorChar

if ($outputDir.TrimEnd($separator) -eq $rootDir.TrimEnd($separator) -or
    $rootDir.StartsWith($outputDir.TrimEnd($separator) + $separator, [System.StringComparison]::OrdinalIgnoreCase))
{
    throw "输出目录不能是项目根目录或它的上级目录：$outputDir"
}

if ([string]::IsNullOrWhiteSpace($Runtime))
{
    $Runtime = switch ($env:PROCESSOR_ARCHITECTURE)
    {
        'AMD64' { 'win-x64' }
        'ARM64' { 'win-arm64' }
        'x86'   { 'win-x86' }
        default { 'win-x64' }
    }
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue))
{
    throw '未找到 dotnet 命令，请先安装 .NET SDK。'
}

$useSingleFile = $SingleFile.IsPresent -and -not $MultiFile.IsPresent
$useSelfContained = $SelfContained.IsPresent
$selfContainedText = $useSelfContained.ToString().ToLowerInvariant()

Write-Step "项目：$projectFile"
Write-Step "配置：$Configuration / $Runtime / SelfContained=$useSelfContained / SingleFile=$useSingleFile"

if (-not $NoClean -and (Test-Path -LiteralPath $outputDir))
{
    Write-Step "清空输出目录：$outputDir"
    try
    {
        Remove-Item -LiteralPath $outputDir -Recurse -Force
    }
    catch
    {
        throw "无法清空输出目录（可能被占用）：$outputDir`r`n$($_.Exception.Message)"
    }
}

if (-not (Test-Path -LiteralPath $outputDir))
{
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
}

$publishArgs = @(
    'publish',
    $projectFile,
    '-c', $Configuration,
    '-r', $Runtime,
    '-o', $outputDir,
    '--self-contained', $selfContainedText,
    "-p:SelfContained=$selfContainedText",
    "-p:PublishSelfContained=$selfContainedText",
    '--nologo',
    '-v:minimal'
)

if ($NoRestore)
{
    $publishArgs += '--no-restore'
}

if ($useSingleFile)
{
    $publishArgs += @(
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true'
    )
}

Write-Step '开始发布...'
Write-Host ('dotnet ' + ($publishArgs -join ' ')) -ForegroundColor DarkGray

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0)
{
    throw "dotnet publish 失败，退出码：$LASTEXITCODE"
}

$exePath = Join-Path $outputDir 'NTFSHardLinkDedup.exe'
if (Test-Path -LiteralPath $exePath -PathType Leaf)
{
    $exeInfo = Get-Item -LiteralPath $exePath
    Write-Step '发布完成'
    Write-Host "输出目录：$outputDir" -ForegroundColor Green
    Write-Host ("主程序  ：{0} ({1:N1} MB)" -f $exeInfo.FullName, ($exeInfo.Length / 1MB)) -ForegroundColor Green
}
else
{
    Write-Step '发布完成'
    Write-Host "输出目录：$outputDir" -ForegroundColor Green
    Write-Host '未找到 NTFSHardLinkDedup.exe，请检查 dotnet publish 输出。' -ForegroundColor Yellow
}
