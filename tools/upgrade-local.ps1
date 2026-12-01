#requires -Version 7.4
# 本机升级。正式发布仍用 release.ps1。
param(
    [Parameter(Position = 0)]
    [ValidateSet('upgrade', 'verify', 'rollback')]
    [string]$Action = 'upgrade',

    [ValidatePattern('^\d{8}-\d{6}-[a-f0-9]{8}$')]
    [string]$RunId,

    [string]$SqlitePath,
    [string]$IsccPath
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$repo = Split-Path -Parent $PSScriptRoot
$local = [Environment]::GetFolderPath('LocalApplicationData')
$data = Join-Path $local 'DiskSense'
$installDir = Join-Path $local 'Programs\DiskSense'
$history = Join-Path $data 'upgrades'
$realDb = Join-Path $data 'cache\snapshots.db'
$taskName = 'DiskSense-DailyScan'
$regPath = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{E5D3E99E-2686-4D91-AA93-53E8B61D0E22}_is1'
$group = Join-Path ([Environment]::GetFolderPath('Programs')) 'DiskSense'
$links = @{
    'desktop.lnk' = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'DiskSense.lnk'
    'start.lnk' = Join-Path $group 'DiskSense.lnk'
    'uninstall.lnk' = Join-Path $group '卸载 DiskSense.lnk'
}
$installedGui = Join-Path $installDir 'DiskSense.App.exe'
$installedCli = Join-Path $installDir 'disksense.exe'
$payload = @('DiskSense.App.exe', 'DiskSense.App.dll', 'disksense.exe', 'disksense.dll',
    'DiskSense.Core.dll', 'DiskSense.ElevatedHelper.exe', 'DiskSense.ElevatedHelper.dll')
$buildId = '{0:yyyyMMdd-HHmmss}-{1}' -f [DateTime]::Now, [Guid]::NewGuid().ToString('N').Substring(0, 8)
$run = Join-Path $history $buildId

function Invoke-Checked([string]$Exe, [string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$([IO.Path]::GetFileName($Exe)) 失败，退出码 $LASTEXITCODE"
    }
}

function Assert-Idle {
    $busy = @(Get-Process -Name 'DiskSense.App', 'disksense', 'DiskSense.ElevatedHelper' -ErrorAction SilentlyContinue)
    if ($busy.Count) { throw '请关闭 DiskSense，并等待扫描或清理完成后重新运行。' }
}

function Assert-Installed {
    $registered = (Get-ItemProperty -LiteralPath "HKCU:\$regPath" -Name InstallLocation).InstallLocation
    if ($registered.TrimEnd('\') -ine $installDir -or -not (Test-Path -LiteralPath $installedGui -PathType Leaf)) {
        throw "没有找到标准当前用户安装：$installDir"
    }
    if ((Get-Item -LiteralPath $installDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "安装目录是链接或挂载点：$installDir"
    }
}

function Test-Program([string]$ProgramDir, [string]$ExpectedVersion) {
    $cli = Join-Path $ProgramDir 'disksense.exe'
    $gui = Join-Path $ProgramDir 'DiskSense.App.exe'
    $probe = Join-Path $run 'probe.db'
    $sandbox = @{
        DISKSENSE_SNAPSHOT_DB = $probe
        DISKSENSE_SETTINGS = Join-Path $run 'probe-settings.json'
        DISKSENSE_AUDIT_DIR = Join-Path $run 'probe-audit'
    }
    $old = @{}
    foreach ($key in $sandbox.Keys) {
        $old[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $sandbox[$key])
    }

    $window = $null
    try {
        if ($ExpectedVersion) {
            $actual = (Invoke-Checked $cli @('--version') | Out-String).Trim()
            if ($actual -cne $ExpectedVersion) { throw "构建号校验失败：$actual（预期 $ExpectedVersion）" }
        }
        $baseline = Join-Path $run 'snapshots-before.db'
        $ids = @()
        $sampleIds = @()
        if (Test-Path -LiteralPath $baseline) {
            Copy-Item -LiteralPath $baseline -Destination $probe
            $ids = @(Invoke-Checked $sqlite @('-readonly', '-batch', 'probe.db', 'SELECT snapshot_id FROM snapshots ORDER BY snapshot_id;'))
            $sampleIds = @(Invoke-Checked $sqlite @('-readonly', '-batch', 'probe.db', 'SELECT max(snapshot_id) FROM snapshots GROUP BY volume_id;'))
        }
        $listing = @(Invoke-Checked $cli @('snapshots', 'list'))
        $listedIds = @($listing | ForEach-Object { if ($_ -match '^\s+#(\d+)') { $Matches[1] } })
        foreach ($id in $ids) {
            if ($id -notin $listedIds) { throw "快照列表缺少历史记录 #$id。" }
        }
        foreach ($id in $sampleIds) {
            $result = Invoke-Checked $cli @('snapshots', 'show', $id) | Out-String
            if ($result -notmatch '(?m)^\s*逻辑大小:') { throw "快照 #$id 无法载入。" }
            Write-Host "已载入历史快照 #$id"
        }

        $scan = Invoke-Checked $cli @('scan', (Join-Path $run 'fixture'), '--json') | Out-String | ConvertFrom-Json
        if ($scan.cancelled -or $scan.files -ne 1) { throw "测试目录扫描结果异常：$($scan.files) 个文件" }

        '{"CheckUpdatesOnStartup":false}' | Set-Content -LiteralPath $sandbox.DISKSENSE_SETTINGS
        $window = Start-Process -FilePath $gui -WindowStyle Minimized -PassThru
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        do {
            Start-Sleep -Milliseconds 250
            $window.Refresh()
            if ($window.HasExited) { throw "GUI 启动失败，退出码 $($window.ExitCode)" }
        } until ($window.MainWindowHandle -ne [IntPtr]::Zero -or [DateTime]::UtcNow -gt $deadline)
        if ($window.MainWindowHandle -eq [IntPtr]::Zero -or -not $window.Responding) {
            throw 'GUI 未打开可响应的主窗口。'
        }
        Write-Host "已核对 $($ids.Count) 份历史记录，GUI 启动和 CLI 扫描通过"
    }
    finally {
        try {
            if ($window -and -not $window.HasExited) {
                if (-not $window.CloseMainWindow() -or -not $window.WaitForExit(5000)) {
                    $window.Kill()
                    $window.WaitForExit()
                }
            }
        }
        finally {
            foreach ($key in $sandbox.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key]) }
            foreach ($file in @($probe, "$probe-wal", "$probe-shm")) {
                if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
            }
        }
    }
}

function Save-Installation {
    $before = Join-Path $run 'before'
    [IO.Directory]::CreateDirectory($before) | Out-Null
    foreach ($name in $links.Keys) {
        if (Test-Path -LiteralPath $links[$name]) {
            Copy-Item -LiteralPath $links[$name] -Destination (Join-Path $before $name)
        }
    }
    Invoke-Checked reg.exe @('export', "HKCU\$regPath", (Join-Path $before 'uninstall.reg'), '/y') | Out-Host
    $before
}

function Restore-Registration([string]$Before) {
    Invoke-Checked reg.exe @('import', (Join-Path $Before 'uninstall.reg')) | Out-Host
    foreach ($name in $links.Keys) {
        $saved = Join-Path $Before $name
        if (Test-Path -LiteralPath $saved) {
            [IO.Directory]::CreateDirectory((Split-Path -Parent $links[$name])) | Out-Null
            Copy-Item -LiteralPath $saved -Destination $links[$name] -Force
        }
        elseif (Test-Path -LiteralPath $links[$name]) {
            Remove-Item -LiteralPath $links[$name] -Force
        }
    }
}

function Repair-LaunchShortcuts {
    $shell = New-Object -ComObject WScript.Shell
    foreach ($name in @('desktop.lnk', 'start.lnk')) {
        $path = $links[$name]
        [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
        $link = $shell.CreateShortcut($path)
        if ($link.TargetPath -ine $installedGui -or $link.WorkingDirectory -ine $installDir) {
            $link.TargetPath = $installedGui
            $link.WorkingDirectory = $installDir
            $link.Save()
        }
    }
}

function Test-Installation([string]$ExpectedProgram) {
    Assert-Installed
    foreach ($relative in $payload) {
        $actual = (Get-FileHash -LiteralPath (Join-Path $installDir $relative)).Hash
        $expected = (Get-FileHash -LiteralPath (Join-Path $ExpectedProgram $relative)).Hash
        if ($actual -ne $expected) { throw "安装文件校验失败：$relative" }
    }

    $shell = New-Object -ComObject WScript.Shell
    foreach ($name in @('desktop.lnk', 'start.lnk')) {
        $path = $links[$name]
        if (-not (Test-Path -LiteralPath $path) -or $shell.CreateShortcut($path).TargetPath -ine $installedGui) {
            throw "快捷方式目标不符：$path"
        }
    }
    Write-Host "已核对桌面和开始菜单入口 → $installedGui"
}

function Set-ScanActions($Task, $Actions) {
    Set-ScheduledTask -TaskName $Task.TaskName -TaskPath $Task.TaskPath -Action $Actions | Out-Null
}

function Test-ScanActions($Task) {
    $current = Get-ScheduledTask -TaskName $Task.TaskName -TaskPath $Task.TaskPath
    if ($current.Actions.Count -ne $Task.Actions.Count) { throw '计划任务动作数量发生变化。' }
    for ($i = 0; $i -lt $Task.Actions.Count; $i++) {
        $entry = $current.Actions[$i]
        if ($entry.Execute -ine $installedCli -or $entry.WorkingDirectory -ine $installDir -or
            $entry.Arguments -cne $Task.Actions[$i].Arguments) { throw '计划任务动作校验失败。' }
    }
}

if (($Action -eq 'rollback') -ne [bool]$RunId) { throw 'rollback 必须指定 -RunId，其他操作自动生成运行编号。' }
if (-not $SqlitePath) { $SqlitePath = (Get-Command sqlite3.exe -ErrorAction Stop).Source }
$sqlite = (Resolve-Path -LiteralPath $SqlitePath).Path

[IO.Directory]::CreateDirectory($history) | Out-Null
$lock = [IO.File]::Open((Join-Path $history 'upgrade.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    [IO.Directory]::CreateDirectory($run) | Out-Null
    Start-Transcript -Path (Join-Path $run 'upgrade.log') | Out-Null
    Push-Location -LiteralPath $run
    try {
        Write-Host "本机 $Action $buildId"
        Write-Host "日志和备份目录 $run"
        if ($Action -ne 'verify') {
            Assert-Installed
            Assert-Idle
        }
        $expectedVersion = ''
        if ($Action -eq 'rollback') {
            $previous = Join-Path $history "$RunId\before"
            $candidate = Join-Path $previous 'program'
            if (-not (Test-Path -LiteralPath (Join-Path $previous 'uninstall.reg')) -or
                -not (Test-Path -LiteralPath (Join-Path $candidate 'disksense.exe'))) {
                throw "找不到可回退的安装备份：$RunId"
            }
        }
        else {
            $dotnet = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet\dotnet.exe'
            if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
            $env:DOTNET_ROOT = Split-Path -Parent $dotnet
            $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
            foreach ($entry in @{ USERPROFILE = 'UserProfile'; APPDATA = 'ApplicationData'; LOCALAPPDATA = 'LocalApplicationData' }.GetEnumerator()) {
                if (-not [Environment]::GetEnvironmentVariable($entry.Key)) {
                    [Environment]::SetEnvironmentVariable($entry.Key, [Environment]::GetFolderPath($entry.Value))
                }
            }
            $version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).
                SelectSingleNode('/Project/PropertyGroup/Version').InnerText
            $expectedVersion = "$version+local.$buildId"
            $candidate = Join-Path $run 'publish'
            Invoke-Checked $dotnet @('build', (Join-Path $repo 'DiskSense.slnx'), '-c', 'Release', '--nologo', '-v', 'q') | Out-Host
            Invoke-Checked $dotnet @('test', (Join-Path $repo 'tests\DiskSense.Core.Tests\DiskSense.Core.Tests.csproj'),
                '-c', 'Release', '--no-build', '--blame-hang', '--blame-hang-timeout', '150S',
                '--logger', 'trx;LogFileName=tests.trx', '--results-directory', $run) | Out-Host
            & (Join-Path $PSScriptRoot 'publish.ps1') -OutDir $candidate -LocalBuildId $buildId
            $packageName = "DiskSense-$version-local-$buildId-setup"
            $installer = Join-Path $run "$packageName.exe"
            $pack = @{
                Version = $version; SkipPublish = $true; IsccPath = $IsccPath
                PublishDir = $candidate; OutputDir = $run; OutputName = $packageName
            }
            & (Join-Path $PSScriptRoot 'build-installer.ps1') @pack | Out-Host
            Set-Location -LiteralPath $run
        }
        if (Test-Path -LiteralPath $realDb -PathType Leaf) {
            Invoke-Checked $sqlite @('-readonly', '-batch', $realDb, '.timeout 5000', '.backup snapshots-before.db')
            $check = @(Invoke-Checked $sqlite @('-readonly', '-batch', 'snapshots-before.db', 'PRAGMA quick_check;'))
            if ($check.Count -ne 1 -or $check[0] -cne 'ok') { throw "快照库副本完整性检查失败：$check" }
        }
        [IO.Directory]::CreateDirectory((Join-Path $run 'fixture')) | Out-Null
        'DiskSense' | Set-Content -LiteralPath (Join-Path $run 'fixture\sample.txt')
        Test-Program $candidate $expectedVersion
        if ($Action -eq 'verify') {
            Write-Host "本机构建 $expectedVersion 验证完成"
            return
        }

        $task = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
        if ($task -and ($task.State -in 'Running', 'Queued' -or -not $task.Actions.Count -or
            @($task.Actions | Where-Object { $_.CimClass.CimClassName -ne 'MSFT_TaskExecAction' -or
                [IO.Path]::GetFileName($_.Execute.Trim('"')) -ine 'disksense.exe' -or
                $_.Arguments -notmatch '^\s*scan\s+' }).Count)) {
            throw '计划任务正在运行或包含无法迁移的动作。'
        }

        $paused = $false
        $moved = $false
        $taskChanged = $false
        try {
            if ($task) {
                Export-ScheduledTask -InputObject $task |
                    Set-Content -LiteralPath (Join-Path $run 'task-before.xml') -Encoding unicode
            }
            if ($task -and $task.Settings.Enabled) {
                Disable-ScheduledTask -InputObject $task | Out-Null
                $paused = $true
            }
            if ($task -and (Get-ScheduledTask -TaskName $taskName -TaskPath '\').State -in 'Running', 'Queued') {
                throw '计划任务正在运行。'
            }
            Assert-Idle
            $before = Save-Installation
            $backupProgram = Join-Path $before 'program'
            [IO.Directory]::Move($installDir, $backupProgram)
            $moved = $true

            if ($Action -eq 'rollback') {
                Copy-Item -LiteralPath $candidate -Destination $installDir -Recurse
                Restore-Registration $previous
                Repair-LaunchShortcuts
            }
            else {
                $log = Join-Path $run 'installer.log'
                $setup = Start-Process -FilePath $installer -WindowStyle Hidden -Wait -PassThru -ArgumentList @(
                    '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOCLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS',
                    '/CURRENTUSER', '/TASKS=desktopicon', '/GROUP=DiskSense', "/DIR=""$installDir""", "/LOG=""$log""")
                if ($setup.ExitCode -ne 0) { throw "安装程序退出码 $($setup.ExitCode)，详见 $log" }
            }

            Test-Installation $candidate
            Test-Program $installDir $expectedVersion
            if ($task) {
                if (@($task.Actions | Where-Object { $_.Execute -ine $installedCli -or $_.WorkingDirectory -ine $installDir }).Count) {
                    $actions = foreach ($entry in $task.Actions) {
                        $action = @{ Execute = $installedCli; WorkingDirectory = $installDir; Argument = $entry.Arguments }
                        if ($entry.Id) { $action.Id = $entry.Id }
                        New-ScheduledTaskAction @action
                    }
                    Set-ScanActions $task $actions
                    $taskChanged = $true
                }
                Test-ScanActions $task
                Write-Host "已核对原计划任务的卷参数与安装入口 → $installedCli"
            }
        }
        catch {
            if ($moved) {
                Write-Warning '本机切换失败，正在还原切换前的安装。'
                if (Test-Path -LiteralPath $installDir) {
                    [IO.Directory]::Move($installDir, (Join-Path $run 'program-failed'))
                }
                [IO.Directory]::Move($backupProgram, $installDir)
                Restore-Registration $before
            }
            if ($taskChanged) { Set-ScanActions $task $task.Actions }
            throw
        }
        finally {
            if ($paused) { Enable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null }
        }
        Write-Host "本机 $Action 完成。回退编号 $buildId"
    }
    finally {
        Pop-Location
        Stop-Transcript | Out-Null
    }
}
finally {
    $lock.Dispose()
}
