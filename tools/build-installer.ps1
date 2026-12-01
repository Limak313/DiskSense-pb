param(
    [string]$Version,
    [switch]$SkipPublish,
    [string]$IsccPath,
    [string]$PublishDir = "$PSScriptRoot\..\publish",
    [string]$OutputDir = "$PSScriptRoot\..\dist",
    [string]$OutputName,
    [ValidatePattern('^[a-f0-9]{32}$')]
    [string]$VerificationId
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $RepoRoot

if (-not $Version) {
    [xml]$props = Get-Content -LiteralPath 'Directory.Build.props' -Raw
    $Version = $props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "版本号必须是 x.y.z：$Version"
}

$Iscc = $IsccPath
if (-not $Iscc) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )
    $Iscc = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $Iscc -or -not (Test-Path -LiteralPath $Iscc)) {
    throw '找不到 Inno Setup 6 的 ISCC.exe，先安装：winget install JRSoftware.InnoSetup'
}

$PublishDir = [IO.Path]::GetFullPath($PublishDir)
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
if (-not $OutputName) { $OutputName = "DiskSense-$Version-setup" }
if (-not $SkipPublish) {
    $env:DOTNET_ROOT = 'C:\Program Files\dotnet'
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'publish.ps1') -OutDir $PublishDir
    if ($LASTEXITCODE -ne 0) { throw 'publish.ps1 失败' }
}
if (-not (Test-Path -LiteralPath (Join-Path $PublishDir 'DiskSense.App.exe'))) {
    throw "publish 目录缺少 DiskSense.App.exe：$PublishDir"
}
if (-not (Test-Path -LiteralPath (Join-Path $PublishDir 'LICENSE-DiskSense.txt') -PathType Leaf)) {
    throw "publish 目录缺少许可证，请重新运行 publish.ps1：$PublishDir"
}
$FileCount = (Get-ChildItem -LiteralPath $PublishDir -Recurse -File).Count
if ($FileCount -lt 400) { throw "publish 文件数异常（$FileCount）" }

$Iss = Join-Path $RepoRoot 'installer\DiskSense.iss'
$CompilerArgs = @("/DMyAppVersion=$Version", "/DMySourceDir=$PublishDir", "/O$OutputDir", "/F$OutputName")
if ($VerificationId) {
    $CompilerArgs += "/DMyInstanceSuffix=-test-$VerificationId"
    $CompilerArgs += "/DMyAppGuid=$(([guid]$VerificationId).ToString('D'))"
}
& $Iscc @CompilerArgs $Iss
if ($LASTEXITCODE -ne 0) { throw "ISCC 编译失败，退出码 $LASTEXITCODE" }

$Installer = Join-Path $OutputDir "$OutputName.exe"
if (-not (Test-Path -LiteralPath $Installer)) { throw "安装包未生成：$Installer" }
$SizeMB = [math]::Round((Get-Item -LiteralPath $Installer).Length / 1MB, 1)
Write-Host "安装包: $Installer ($SizeMB MB，源 $FileCount 个文件)"
