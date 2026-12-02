# DiskSense 发布脚本：三件套（GUI/CLI/提权助手）打进同一个自包含目录
param(
    [string]$OutDir = "$PSScriptRoot\..\publish",
    [ValidatePattern('^[a-zA-Z0-9-]+$')]
    [string]$LocalBuildId
)
$ErrorActionPreference = "Stop"
$OutPath = [System.IO.Path]::GetFullPath($OutDir)
$RepoRoot = [System.IO.Path]::GetFullPath("$PSScriptRoot\..")

# 默认目录只用于构建产物，清空后发布以免混入旧依赖。自定义目录必须为空。
$defaultOutPath = Join-Path $RepoRoot 'publish'
if (Test-Path -LiteralPath $OutPath) {
    $existing = Get-Item -LiteralPath $OutPath -Force
    if (-not $existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "发布目录必须是普通目录: $OutPath"
    }
    if (Get-ChildItem -LiteralPath $OutPath -Force | Select-Object -First 1) {
        if ($existing.FullName -ine $defaultOutPath -or
            -not (Test-Path -LiteralPath (Join-Path $OutPath 'DiskSense.App.exe') -PathType Leaf)) {
            throw "发布目录已包含文件，请指定一个空目录: $OutPath"
        }
        Remove-Item -LiteralPath $existing.FullName -Recurse -Force
        Write-Host "已清空旧发布目录: $OutPath"
    }
}

Write-Host "== DiskSense 自包含发布 -> $OutPath =="
$buildProperties = @('-p:DebugType=none', '-p:DebugSymbols=false')
if ($LocalBuildId) { $buildProperties += "-p:DiskSenseLocalBuildId=$LocalBuildId" }
dotnet publish "$PSScriptRoot\..\src\DiskSense.Cli"             -c Release -r win-x64 --self-contained true -o $OutPath --nologo -v q @buildProperties
if ($LASTEXITCODE -ne 0) { throw "CLI 发布失败" }
dotnet publish "$PSScriptRoot\..\src\DiskSense.App"             -c Release -r win-x64 --self-contained true -o $OutPath --nologo -v q @buildProperties
if ($LASTEXITCODE -ne 0) { throw "GUI 发布失败" }
dotnet publish "$PSScriptRoot\..\src\DiskSense.ElevatedHelper"  -c Release -r win-x64 --self-contained true -o $OutPath --nologo -v q @buildProperties
if ($LASTEXITCODE -ne 0) { throw "提权助手发布失败" }

# 使用说明
@"
DiskSense — 磁盘占用分析与清理
=============================================
DiskSense.App.exe              图形界面（双击运行）
disksense.exe                  命令行工具
  disksense --version           显示版本与本机构建号
  disksense volumes            列出所有卷
  disksense scan C:\           扫描占用
  disksense scan C:\ --incremental
                               基于最近合格快照增量重扫（隐含 --save --ledger；
                               无合格基底自动回退全量）
  disksense scan C:\ --save    扫描并保存快照（--ledger 连逐文件流水一起存）
  disksense scan C:\ --incremental --save --quiet
                               定时任务用：不打印进度与结果，失败退出码 2
  disksense analyze C:\        三类归因 + 应用体积
  disksense analyze C:\ --from-snapshot latest
                               直接用最近快照出归因报告（不重新扫描）
  disksense snapshots list     快照列表（show <id> / prune [盘符] [--keep N]）
  disksense suggest            干跑清理建议
  disksense clean --all-safe --yes   批量移入回收站（仅符合条件的安全级规则）
DiskSense.ElevatedHelper.exe   提权助手（由主程序自动拉起，无需直接运行）
rules\                         清理规则（YAML，可自行增改）

定时扫描：仓库 tools\schedule.ps1 install 注册每日 03:00 计划任务（当前用户、
受限权限、每个固定卷一条增量扫描）；status 查看，remove 卸载。默认优先使用
本机安装目录的 disksense.exe。

快照缓存：%LOCALAPPDATA%\DiskSense\cache\snapshots.db（WAL，schema v5）。
GUI 扫描成功后默认自动保存（settings.json 的 AutoSnapshot/IncrementalRescan/
CollectFileRecords 可调），每卷默认保留最近 8 份；快照可能过时，载入/使用时会提示。
增量重扫漏检边界（就地改写/ACL/云水合等）见 docs/设计-快照增量重扫-v2.md §5。

安全设计：默认回收站；WinSxS 等系统目录只走官方命令；所有删除有审计日志
（%LOCALAPPDATA%\DiskSense\audit）。高危规则默认隐藏。清理建议永远现场评估，
绝不消费快照。
"@ | Out-File -FilePath "$OutPath\使用说明.txt" -Encoding utf8

Copy-Item -LiteralPath (Join-Path $RepoRoot 'LICENSE') -Destination (Join-Path $OutPath 'LICENSE-DiskSense.txt')
Copy-Item -LiteralPath (Join-Path $RepoRoot 'licenses') -Destination $OutPath -Recurse

# 复用实际还原的依赖版本，随二进制分发 NuGet 包中附带的许可与声明。
$assets = Get-Content -LiteralPath (Join-Path $RepoRoot 'src\DiskSense.App\obj\project.assets.json') -Raw |
    ConvertFrom-Json -AsHashtable
$dependencies = Get-Content -LiteralPath (Join-Path $OutPath 'DiskSense.App.deps.json') -Raw |
    ConvertFrom-Json -AsHashtable
$licensePackages = @{
    'Microsoft.NETCore.App.Runtime.win-x64' = @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')
    'Microsoft.WindowsDesktop.App.Runtime.win-x64' = @('LICENSE')
    'CommunityToolkit.Mvvm' = @('License.md', 'ThirdPartyNotices.txt')
    'SQLite' = @('LICENSE.txt')
}
foreach ($package in $licensePackages.Keys) {
    $reference = $dependencies.libraries.Keys | Where-Object { $_ -match "^(runtimepack\.)?$([regex]::Escape($package))/" }
    if (-not $reference) { throw "发布依赖中缺少 $package" }
    $packagePath = $reference.Replace('runtimepack.', '').ToLowerInvariant()
    $source = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $packagePath } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
    if (-not $source) { throw "找不到已还原的依赖 $reference" }
    foreach ($name in $licensePackages[$package]) {
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination (Join-Path $OutPath "licenses\$package-$name")
    }
}

# 校验产物
$required = "DiskSense.App.exe", "disksense.exe", "DiskSense.ElevatedHelper.exe", "rules", "使用说明.txt", "LICENSE-DiskSense.txt", "licenses"
foreach ($f in $required) {
    if (-not (Test-Path (Join-Path $OutPath $f))) { throw "缺少产物: $f" }
}
$size = (Get-ChildItem $OutPath -Recurse | Measure-Object Length -Sum).Sum
Write-Host ("完成。共 {0} 个文件，总大小 {1:N0} MB" -f (Get-ChildItem $OutPath -Recurse -File).Count, ($size / 1MB))
