<#
.SYNOPSIS
    NPSTaskbarWidget（任务栏组件）插件打包脚本。

.DESCRIPTION
    把插件编译成一个「不依赖任何第三方 DLL」的单文件 NpsTaskbarWidget.dll，输出到 .\dist\。

    为什么只要一个 dll 就够：宿主加载插件时会把 NotchPeninsula / SkiaSharp 这类
    已经被主程序加载过的程序集交回默认上下文（PluginLoadContext 的共享策略），
    所以插件目录里不需要、也不应该再带一份宿主或 SkiaSharp。

    产出可以直接丢进宿主的 plugins 目录，两种布局都能被自动识别：
        <宿主目录>\plugins\NpsTaskbarWidget.dll                单文件布局
        <宿主目录>\plugins\NpsTaskbarWidget\NpsTaskbarWidget.dll   目录布局

    ⚠️ 编译期引的是 refs\NotchPeninsula.ref.dll（宿主的**参考程序集**，
       AssemblyVersion 恒为 0.0.0.0），不是 ProjectReference —— 这样插件对
       老 / 新宿主都能加载。宿主 PluginApi 有新增成员时才需要刷一次：
            dotnet build NpsTaskbarWidget.csproj -t:RefreshHostRef

.PARAMETER Configuration
    构建配置，默认 PluginRelease（与 README 里记录的一致）。

.PARAMETER NoRestore
    跳过 NuGet 还原（依赖没变动时可以省几秒）。

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Configuration Release
    .\build.ps1 -NoRestore
#>
[CmdletBinding()]
param(
    [ValidateSet('PluginRelease', 'Release', 'Debug')]
    [string]$Configuration = 'PluginRelease',

    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'

$root       = $PSScriptRoot
$project    = Join-Path $root 'NpsTaskbarWidget.csproj'
$distDir    = Join-Path $root 'dist'
$targetDll  = Join-Path $distDir 'NpsTaskbarWidget.dll'
$builtDll   = Join-Path $root "bin\$Configuration\net10.0-windows10.0.19041.0\NpsTaskbarWidget.dll"
$hostRef    = Join-Path $root 'refs\NotchPeninsula.ref.dll'

Write-Host ''
Write-Host '  任务栏组件 插件打包' -ForegroundColor Cyan -NoNewline
Write-Host "  ($Configuration)" -ForegroundColor DarkGray

# ----------------------------------------------------------- 0/3 前置检查
if (-not (Test-Path -LiteralPath $hostRef)) {
    throw "缺少 refs\NotchPeninsula.ref.dll（宿主参考程序集）。请先执行：dotnet build NpsTaskbarWidget.csproj -t:RefreshHostRef"
}

# ---------------------------------------------------------------- 1/3 编译
Write-Host '  [1/3] 编译…' -ForegroundColor Yellow

$buildArgs = @($project, '-c', $Configuration, '-v', 'm', '-nologo', '-p:UseAppHost=false')
if ($NoRestore) { $buildArgs += '--no-restore' }

& dotnet build @buildArgs
if ($LASTEXITCODE -ne 0) { throw "编译失败（dotnet build 退出码 $LASTEXITCODE）" }
if (-not (Test-Path -LiteralPath $builtDll)) { throw "找不到编译产物：$builtDll" }

# ------------------------------------------------------- 2/3 准备输出目录
Write-Host '  [2/3] 准备 dist 目录…' -ForegroundColor Yellow

if (-not (Test-Path -LiteralPath $distDir)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}
else {
    # 只清掉上一次打包留下的文件，不碰目录里的其它东西
    Get-ChildItem -LiteralPath $distDir -File |
        Where-Object { $_.Extension -in '.dll', '.pdb', '.xml' } |
        Remove-Item -Force -ErrorAction SilentlyContinue
}

# ------------------------------------------------------------- 3/3 出包
Write-Host '  [3/3] 输出单文件 dll…' -ForegroundColor Yellow

Copy-Item -LiteralPath $builtDll -Destination $targetDll -Force

$file    = Get-Item -LiteralPath $targetDll
$size    = [math]::Round($file.Length / 1KB, 1)
$hash    = (Get-FileHash -LiteralPath $targetDll -Algorithm SHA256).Hash.Substring(0, 16)
$version = (Select-String -LiteralPath $project -Pattern '<Version>(.+?)</Version>').Matches[0].Groups[1].Value

Write-Host ''
Write-Host "  完成 → $targetDll" -ForegroundColor Green
Write-Host "  版本   $version" -ForegroundColor DarkGray
Write-Host "  大小   $size KB" -ForegroundColor DarkGray
Write-Host "  SHA256 $hash…" -ForegroundColor DarkGray
Write-Host ''
Write-Host '  部署：把 NpsTaskbarWidget.dll 放进宿主的 plugins 目录，重启宿主或在插件中心热重载' -ForegroundColor DarkGray
Write-Host '    <宿主目录>\plugins\NpsTaskbarWidget.dll' -ForegroundColor DarkGray
Write-Host '    <宿主目录>\plugins\NpsTaskbarWidget\NpsTaskbarWidget.dll' -ForegroundColor DarkGray
Write-Host ''
