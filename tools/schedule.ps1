<#
.SYNOPSIS
  注册/查看/卸载 DiskSense 每日增量扫描计划任务。

.DESCRIPTION
  默认每日 03:00 以当前用户身份（受限权限，不要管理员）运行：
    disksense.exe scan <卷> --incremental --save --quiet

  每个固定卷一个动作，串行执行；--quiet 不打印进度，只靠退出码表示成败。
  install 会把任务 XML 备份到 %LOCALAPPDATA%\DiskSense\schedule，remove 一并清理。

.EXAMPLE
  pwsh -File tools/schedule.ps1 install
  pwsh -File tools/schedule.ps1 install -Volumes 'C:\','D:\' -Time 02:30
  pwsh -File tools/schedule.ps1 status
  pwsh -File tools/schedule.ps1 remove
#>
param(
    [Parameter(Position = 0)]
    [ValidateSet('install', 'remove', 'status')]
    [string]$Action = 'status',

    [string]$ExePath,
    [string]$TaskName = 'DiskSense-DailyScan',
    [string]$Time = '03:00',
    [string[]]$Volumes,
    [switch]$WhatIf
)

$ErrorActionPreference = 'Stop'

function Get-DefaultVolumes {
    [System.IO.DriveInfo]::GetDrives() |
        Where-Object { $_.DriveType -eq [System.IO.DriveType]::Fixed -and $_.IsReady } |
        ForEach-Object { $_.RootDirectory.FullName }
}

function Format-Volume([string]$v) {
    if ($v -match '^([A-Za-z]):[\\/]?$') { return "$($Matches[1].ToUpperInvariant()):\" }
    throw "请输入固定卷根（例如 C:\）。无效值：$v"
}

# Windows 命令行里，引号前的反斜杠会被当作转义：卷根 "C:\" 必须写成 "C:\\"，
# 否则 Task Scheduler 传参时会把收尾引号吃掉，disksense 收到畸形参数后退出 2。
function Quote-Arg([string]$s) {
    $trailing = [regex]::Match($s, '\\+$').Value
    if ($trailing) {
        $s = $s.Substring(0, $s.Length - $trailing.Length) + ($trailing + $trailing)
    }
    return '"' + $s + '"'
}

function Get-ScheduleXmlPath {
    $dataDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DiskSense\schedule'
    return Join-Path $dataDir "$TaskName.xml"
}

function Show-Status {
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if (-not $task) {
        Write-Output "未安装计划任务: $TaskName"
        $script:statusCode = 1
        return
    }

    $info = Get-ScheduledTaskInfo -TaskName $TaskName
    Write-Output "任务: $TaskName    状态: $($task.State)"
    Write-Output "触发: $($task.Triggers | ForEach-Object { $_.StartBoundary } | Select-Object -First 1)"
    Write-Output "身份: $($task.Principal.UserId)    运行级别: $($task.Principal.RunLevel)    登录类型: $($task.Principal.LogonType)"
    foreach ($a in $task.Actions) {
        Write-Output "动作: $($a.Execute) $($a.Arguments)"
    }
    Write-Output "上次运行: $($info.LastRunTime)    结果: $($info.LastTaskResult)    下次运行: $($info.NextRunTime)"
    $script:statusCode = 0
}

if ($Action -eq 'status') {
    $script:statusCode = 0
    Show-Status
    exit $script:statusCode
}

if ($Action -eq 'remove') {
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($task) {
        if ($WhatIf) {
            Write-Output "DRY_RUN 将卸载计划任务: $TaskName"
        } else {
            Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
            Write-Output "已卸载计划任务: $TaskName"
        }
    } else {
        Write-Output "计划任务不存在: $TaskName"
    }

    $xml = Get-ScheduleXmlPath
    if (Test-Path -LiteralPath $xml) {
        if ($WhatIf) {
            Write-Output "DRY_RUN 将删除 XML 备份: $xml"
        } else {
            Remove-Item -LiteralPath $xml -Force
            $dir = Split-Path -Parent $xml
            if ((Get-ChildItem -LiteralPath $dir -Force | Measure-Object).Count -eq 0) {
                Remove-Item -LiteralPath $dir -Force
            }
            Write-Output "已删除 XML 备份: $xml"
        }
    }
    exit 0
}

# ---------- install ----------

if (-not $ExePath) {
    $installedExe = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\DiskSense\disksense.exe'
    $ExePath = if (Test-Path -LiteralPath $installedExe -PathType Leaf) { $installedExe } else { "$PSScriptRoot\..\publish\disksense.exe" }
}
$exe = (Resolve-Path -LiteralPath $ExePath).Path
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw "找不到 disksense.exe: $ExePath"
}
if ($exe -notmatch 'disksense\.exe$') {
    throw "ExePath 必须指向 disksense.exe: $exe"
}

$when = [datetime]::ParseExact($Time, 'HH:mm', [System.Globalization.CultureInfo]::InvariantCulture)
$volumeList = if ($Volumes) { @($Volumes | ForEach-Object { Format-Volume $_ } | Select-Object -Unique) } else { @(Get-DefaultVolumes) }
if ($volumeList.Count -eq 0) {
    throw "没有可用的固定卷；用 -Volumes 'C:\' 显式指定。"
}
foreach ($v in $volumeList) {
    $drive = [System.IO.DriveInfo]::new($v)
    if (-not $drive.IsReady -or $drive.DriveType -ne [System.IO.DriveType]::Fixed) {
        throw "不是就绪的固定卷: $v"
    }
}

$workDir = Split-Path -Parent $exe
$actions = foreach ($v in $volumeList) {
    New-ScheduledTaskAction -Execute $exe -Argument "scan $(Quote-Arg $v) --incremental --save --quiet" -WorkingDirectory $workDir
}
$trigger = New-ScheduledTaskTrigger -Daily -At $when
$user = if ($env:USERDOMAIN) { "$env:USERDOMAIN\$env:USERNAME" } else { $env:USERNAME }
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit (New-TimeSpan -Hours 2) `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries

Write-Output "任务: $TaskName"
Write-Output "时间: 每日 $($when.ToString('HH:mm'))    身份: $user（受限权限，交互登录时运行）"
foreach ($v in $volumeList) {
    Write-Output "动作: $exe scan $(Quote-Arg $v) --incremental --save --quiet"
}
Write-Output "说明: 任务不提权；USN 精确读取需管理员，普通权限自动降级为 mtime 兼容模式。"

if ($WhatIf) {
    Write-Output "DRY_RUN 未注册计划任务。"
    exit 0
}

Register-ScheduledTask -TaskName $TaskName -Action $actions -Trigger $trigger `
    -Principal $principal -Settings $settings -Force `
    -Description 'DiskSense 每日增量扫描并保存快照（只读扫描，不清理任何文件）。' | Out-Null

$xml = Get-ScheduleXmlPath
$dir = Split-Path -Parent $xml
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$xmlText = Export-ScheduledTask -TaskName $TaskName
$xmlText = $xmlText -replace 'encoding="UTF-16"', 'encoding="UTF-8"'
$xmlText | Set-Content -LiteralPath $xml -Encoding utf8NoBOM

Write-Output "已注册计划任务: $TaskName"
Write-Output "XML 备份: $xml"
