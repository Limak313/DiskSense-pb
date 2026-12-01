#requires -Version 7.4
param(
    [string]$PublishDir = (Join-Path $PSScriptRoot '..\publish'),
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) 'DiskSense-installer-tests'),
    [string]$IsccPath
)

$ErrorActionPreference = 'Stop'
if (-not $IsccPath) {
    $IsccPath = @(
        (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $IsccPath) { throw '找不到 Inno Setup 6，请安装或指定 -IsccPath' }

$verificationGuid = [guid]::NewGuid()
$verificationId = $verificationGuid.ToString('N')
$appName = "DiskSense-test-$verificationId"
$appId = $verificationGuid.ToString('B')
$runDir = Join-Path ([IO.Path]::GetFullPath($WorkDir)) $verificationId
New-Item -ItemType Directory -Path $runDir | Out-Null
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\${appId}_is1"
$userDataDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DiskSense'
$desktopLink = Join-Path ([Environment]::GetFolderPath('Desktop')) "$appName.lnk"
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) $appName
$menuLink = Join-Path $startMenu 'DiskSense.lnk'
$uninstallLink = Join-Path $startMenu '卸载 DiskSense.lnk'
$publishRoot = (Resolve-Path -LiteralPath $PublishDir).Path
$installedFiles = @(Get-ChildItem -LiteralPath $publishRoot -Recurse -File | ForEach-Object {
    [IO.Path]::GetRelativePath($publishRoot, $_.FullName)
})
$failures = 0

function Check([string]$Name, [bool]$Ok, [string]$Detail = '') {
    if ($Ok) { Write-Host "  [PASS] $Name $Detail" -ForegroundColor Green }
    else { Write-Host "  [FAIL] $Name $Detail" -ForegroundColor Red; $script:failures++ }
}

function Get-UserDataFingerprint {
    if (-not (Test-Path -LiteralPath $userDataDir)) { return 'missing' }
    $settings = Join-Path $userDataDir 'settings.json'
    $settingsHash = if (Test-Path -LiteralPath $settings) { (Get-FileHash -LiteralPath $settings).Hash }
    $files = Get-ChildItem -LiteralPath $userDataDir -Recurse -File | Sort-Object FullName | ForEach-Object {
        "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)"
    }
    return "$settingsHash|$($files -join '|')"
}

function Install-Package([string]$Package, [string]$AppDir, [string]$LogPath) {
    $process = Start-Process -FilePath $Package -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/TASKS=desktopicon',
        "/DIR=""$AppDir""", "/GROUP=""$appName""", "/LOG=""$LogPath"""
    ) -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "安装退出码 $($process.ExitCode)，日志 $LogPath" }
}

function Test-ProgramStartup([string]$AppDir, [string]$CaseDir) {
    $out = & (Join-Path $AppDir 'disksense.exe') 2>&1 | Out-String
    Check 'CLI 打印用法' ($LASTEXITCODE -eq 0 -and $out -match '用法')
    $settingsPath = Join-Path $CaseDir 'settings.json'
    Set-Content -LiteralPath $settingsPath '{"CheckUpdatesOnStartup":false}'
    $gui = Start-Process -FilePath (Join-Path $AppDir 'DiskSense.App.exe') -PassThru -WindowStyle Hidden -Environment @{
        DISKSENSE_SETTINGS = $settingsPath
        DISKSENSE_SNAPSHOT_DB = Join-Path $CaseDir 'snapshots.db'
        DISKSENSE_AUDIT_DIR = Join-Path $CaseDir 'audit'
    }
    try {
        Start-Sleep -Seconds 3
        Check 'GUI 进程存活' (-not $gui.HasExited)
    }
    finally {
        if (-not $gui.HasExited) { $gui.Kill(); $gui.WaitForExit() }
    }
}

function Test-Uninstall([string]$CaseName, [string]$LegacyPackage, [switch]$SeedFiles) {
    $caseDir = Join-Path $runDir $CaseName
    $appDir = Join-Path $caseDir 'app'
    New-Item -ItemType Directory -Path $caseDir | Out-Null
    Write-Host "== $CaseName"
    $expectedHashes = @{}
    if ($SeedFiles) {
        foreach ($relativePath in @('预置 文件.txt', 'rules\我的备注.txt', '自有目录\子目录\预置.bin')) {
            if ($relativePath -in $installedFiles) { throw "测试文件与安装包重名：$relativePath" }
            $path = Join-Path $appDir $relativePath
            New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
            [IO.File]::WriteAllBytes($path, [byte[]](0, 255, 128, 10, 13))
            $expectedHashes[$relativePath] = (Get-FileHash -LiteralPath $path).Hash
        }
    }

    $uninstaller = Join-Path $appDir 'unins000.exe'
    if ($LegacyPackage) {
        Install-Package $LegacyPackage $appDir (Join-Path $caseDir 'legacy-install.log')
        $legacyLog = Join-Path $appDir 'unins000.dat'
        $oldHash = (Get-FileHash -LiteralPath $legacyLog).Hash
    }
    try {
        Install-Package $installer $appDir (Join-Path $caseDir 'install.log')
        if ($LegacyPackage) {
            Check '覆盖升级替换旧卸载记录' ((Get-FileHash -LiteralPath $legacyLog).Hash -ne $oldHash)
        }
        $missingFiles = @($installedFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $appDir $_) -PathType Leaf) })
        Check '安装包文件安装齐全' ($missingFiles.Count -eq 0) ($missingFiles -join ', ')
        $reg = Get-ItemProperty -LiteralPath $uninstallKey -ErrorAction SilentlyContinue
        Check '卸载注册项指向测试目录' ($reg.InstallLocation -eq "$appDir\" -and $reg.UninstallString -eq ('"{0}"' -f $uninstaller))
        $shell = New-Object -ComObject WScript.Shell
        foreach ($link in @($desktopLink, $menuLink, $uninstallLink)) {
            $expectedTarget = if ($link -eq $uninstallLink) { $uninstaller } else { Join-Path $appDir 'DiskSense.App.exe' }
            Check '快捷方式指向测试安装' ((Test-Path -LiteralPath $link) -and $shell.CreateShortcut($link).TargetPath -eq $expectedTarget) (Split-Path -Leaf $link)
        }
        if ($CaseName -eq 'fresh-with-files') { Test-ProgramStartup $appDir $caseDir }
    }
    finally {
        if (Test-Path -LiteralPath $uninstaller -PathType Leaf) {
            $uninstallLog = Join-Path $caseDir 'uninstall.log'
            $process = Start-Process -FilePath $uninstaller -ArgumentList @(
                '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=""$uninstallLog"""
            ) -WindowStyle Hidden -Wait -PassThru
            Check '卸载程序正常退出' ($process.ExitCode -eq 0) "exit=$($process.ExitCode)"
            $deadline = [DateTime]::UtcNow.AddSeconds(10)
            while ((Test-Path -LiteralPath $uninstaller) -and [DateTime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 200
            }
        }
        else { Check '卸载程序存在' $false }
    }

    Check '卸载程序与记录已移除' (-not (Test-Path -LiteralPath $uninstaller) -and
        -not (Test-Path -LiteralPath (Join-Path $appDir 'unins000.dat')))
    Check '测试快捷方式与注册项已移除' (-not (Test-Path -LiteralPath $desktopLink) -and
        -not (Test-Path -LiteralPath $startMenu) -and -not (Test-Path -LiteralPath $uninstallKey))

    if ($SeedFiles) {
        foreach ($relativePath in $expectedHashes.Keys) {
            $path = Join-Path $appDir $relativePath
            Check '预置文件内容保留' ((Test-Path -LiteralPath $path -PathType Leaf) -and
                (Get-FileHash -LiteralPath $path).Hash -eq $expectedHashes[$relativePath]) $relativePath
        }
        $unexpectedFiles = @(if (Test-Path -LiteralPath $appDir) {
            Get-ChildItem -LiteralPath $appDir -Force -File -Recurse | Where-Object {
                -not $expectedHashes.ContainsKey([IO.Path]::GetRelativePath($appDir, $_.FullName))
            }
        })
        Check '安装目录只剩预置文件' ($unexpectedFiles.Count -eq 0) ($unexpectedFiles.Name -join ', ')
    }
    else { Check '安装器创建的空目录已移除' (-not (Test-Path -LiteralPath $appDir)) }
}

Write-Host "测试日志 $runDir"
$build = @{
    SkipPublish = $true
    PublishDir = $publishRoot
    IsccPath = $IsccPath
    OutputDir = $runDir
    OutputName = 'setup-test'
    VerificationId = $verificationId
}
& (Join-Path $PSScriptRoot 'build-installer.ps1') @build
$installer = Join-Path $runDir 'setup-test.exe'

# 最小旧版夹具，只给当次测试实例写入旧版的整目录卸载记录。
$legacyIss = Join-Path $runDir 'legacy.iss'
$legacyInstaller = Join-Path $runDir 'legacy-setup.exe'
@"
[Setup]
AppId={$appId
AppName=$appName
AppVersion=1.2.4
DefaultDirName={localappdata}\Programs\$appName
DefaultGroupName=$appName
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[UninstallDelete]
Type: filesandordirs; Name: "{app}"
"@ | Set-Content -LiteralPath $legacyIss
& $IsccPath /Q "/O$runDir" /Flegacy-setup $legacyIss
if ($LASTEXITCODE -ne 0) { throw "旧版卸载记录夹具编译失败，退出码 $LASTEXITCODE" }

$dataBefore = Get-UserDataFingerprint
Test-Uninstall 'fresh-with-files' -SeedFiles
Test-Uninstall 'upgrade-with-files' -LegacyPackage $legacyInstaller -SeedFiles
Test-Uninstall 'fresh-empty-directory'
Check '本机用户数据指纹一致' ((Get-UserDataFingerprint) -ceq $dataBefore)
if ($failures -gt 0) { throw "FAILED：$failures 项，日志 $runDir" }
Write-Host 'ALL_PASS：安装、运行和按记录卸载，预置文件保留' -ForegroundColor Green
