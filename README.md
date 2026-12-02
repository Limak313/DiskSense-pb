# DiskSense — 磁盘占用分析与清理

[![CI](https://github.com/Limak313/DiskSense-pb/actions/workflows/ci.yml/badge.svg)](https://github.com/Limak313/DiskSense-pb/actions/workflows/ci.yml)

Windows 上的磁盘占用分析与清理工具：先看清空间到底被谁吃掉，再按规则安全地清掉。
使用 C#、.NET 10 和 WPF。磁盘扫描、清理、快照及审计均在本机处理。更新检查可关闭，只向 GitHub 查询公开发行版本。

变更记录见 [CHANGELOG.md](CHANGELOG.md)；发版流程与核验步骤见 [docs/发布检查单.md](docs/发布检查单.md)。

文档：

- [用户手册](docs/用户手册.md)：安装、扫描、清理、快照、设置、CLI 与常见问题。
- [规则编写指南](docs/规则编写指南.md)：YAML 字段、四种目标模式、安全围栏与上线验证。
- [架构总览](docs/架构总览.md)：分层、主数据流、快照/增量与安全设计。

## 能做什么

- **空间地图（treemap）**：squarified 布局一次画完，两层下钻（卷 → 目录），悬停显示占用比例与文件数；布局在后台线程计算，下钻/上钻/回根期间状态条显示「布局计算中」，大目录长尾自动折叠为「其他」。
- **目录树 / 空间分析**：按目录聚合大小，三类归因（应用 / 系统 / 用户）并单列开发缓存与其他，另有应用归因；目录树启用容器回收虚拟化，展开时后台排序、每 2,000 个节点提交一批，百万文件快照下首批子项约 0.16 s 可见。
- **清理建议**：23 条 YAML 规则（safe / cautious / advanced 三级），规则可增改；每条给出预计处理体积与影响面。
- **快照缓存**：SQLite 落地扫描结果，支持基于快照的增量重扫（目录 mtime 初筛 + USN journal 变更集并集 + 目录改名按路径整树复用；无合格基底/ journal 失效自动回退全量，普通权限自动降级为 mtime 兼容模式）；文件流水按差异链只写变更行（链断/超深自动压实全量）；快照管理页可列出、载入、删除或对比同一扫描根的快照，并按每卷 8 份保留。对比会列出估算占用增长和减少最大的目录。
- **设置页**：自动保存快照 / 优先增量重扫 / 采集逐文件流水 / 增量容差（10–2000ms） / 启动检查新版本，保存即写 `settings.json`；可打开设置文件与审计目录。清理始终人工确认，不提供自动清理开关。
- **更新检查**：启动后在后台请求 GitHub `releases/latest`，版本更高时顶栏显示「有新版本」，点击打开 Release 页；只提示、不自动下载，失败静默且不阻塞启动。
- **每日定时扫描**：`disksense scan --quiet` 只走退出码；`tools/schedule.ps1 install` 注册每日 03:00 的当前用户计划任务（每个固定卷一条增量扫描，失败退出码 2），默认优先使用已安装的 CLI，`status` / `remove` 管理。
- **清理执行**按规则过安全断言，结果分别显示移入回收站、永久删除的逻辑体积和卷可用空间的实测差值。默认批量只选择可移入回收站的安全级规则，清空回收站需单独确认。失败明细可重试已知的失败路径、导出 CSV 或复制原因汇总。

## 安全设计（不可破坏的底线）

- 不存在接受裸路径的清理入口：所有删除都必须携带规则 ID 并过 `Safety/Guard`（等值保护清单 + Windows 子树窄白名单 + 规则围栏 + `GetLongPathName` 防别名）。
- WinSxS / System32 / Installer 永不直接删，只走 DISM 等官方命令。
- 管理员助手只执行编译进程序的动作。一次性本机管道核对实际调用进程与本次启动的助手，清理结果由前端写审计。
- `mode: files` 的锚点只是递归枚举起点：结构性路径（卷根、`C:\Windows`、`C:\Users`、Program Files、ProgramData、AppData 本体、WindowsApps、OneDrive 本体）等于即拒，且必须配非空 `include`，否则加载即 fail-closed。
- 默认回收站；所有删除写 JSONL 审计（`%LOCALAPPDATA%\DiskSense\audit`），失败条目带失败归类（被占用 / 无权限 / 安全拦截等）。
- 删除前二次断言（TOCTOU 收紧）：对象或父目录在清理前变成链接/挂载点、或不再位于规则围栏内时，按单项失败中止，不删链接存根；只接受本机磁盘路径，UNC/设备路径一律拒绝。
- 高危规则（advanced）默认隐藏。快照缓存是唯一"可牺牲"组件：清理建议永远现场评估，绝不消费快照。

## 已知限制

- 高危（advanced）规则默认不展示、不执行，当前没有解锁入口。
- 目录估算占用按文件长度对齐簇大小，压缩文件、稀疏文件和硬链接可能使估算偏离实际分配空间。
- 回收站删除单条路径上限 240 字符，超长路径只能永久删除或手工处理。
- 快照差异链目前只对 `file_records` 做增量，`dirs/top_files/ext_stats` 仍每份全量。
- 普通权限无法读取受保护的回收站清理目标时，清理建议显示体积未知或已统计的下限。执行仍需确认和 UAC 授权。
- 管理员权限下的真实 USN rename 链路已复核（`exact` 模式、改名快路径、检查点推进与全量等价）；普通权限自动降级为 mtime `compat` 模式。

## 安装

支持 Windows 10/11 x64。在 [Releases](https://github.com/Limak313/DiskSense-pb/releases) 手动下载公开预览版，也可按下文在 Windows 上构建。预发行版在 GitHub 上单独标记，应用内更新检查只查询正式版。

- `DiskSense-<版本>-setup.exe` 默认免管理员安装到 `%LOCALAPPDATA%\Programs\DiskSense`，创建开始菜单与桌面快捷方式。卸载按本次安装记录移除程序和快捷方式，保留安装目录里额外存放的文件，以及 `%LOCALAPPDATA%\DiskSense` 下的快照、审计与设置。
- `DiskSense-<版本>-win-x64.zip`：免安装，解压后直接运行 `publish\DiskSense.App.exe`。

安装包由 Inno Setup 6 编译；本地构建：

```powershell
winget install JRSoftware.InnoSetup
pwsh -File tools/build-installer.ps1              # 刷新 publish 后生成 dist\DiskSense-<版本>-setup.exe
pwsh -File tools/build-installer.ps1 -SkipPublish # 复用现有 publish
pwsh -File tools/cap-installer.ps1                # 静默安装/运行/卸载/数据保留验收（ALL_PASS）
```

### 本机升级

更新仓库源码后，关闭 DiskSense 并等待正在执行的扫描或清理完成。从仓库根目录运行以下命令。需要 PowerShell 7.4+、.NET 10 SDK、Inno Setup 6 和 PATH 中的 `sqlite3.exe`。

```powershell
pwsh -File tools/upgrade-local.ps1 upgrade
pwsh -File tools/upgrade-local.ps1 verify                   # 只构建、打包和验收
pwsh -File tools/upgrade-local.ps1 rollback -RunId <编号>   # 使用升级结束时打印的回退编号
```

升级先跑完整测试，再用真实快照库的 SQLite 备份验证历史列表、每卷最新快照、CLI 扫描和 GUI 启动。通过后才替换 `%LOCALAPPDATA%\Programs\DiskSense`，并复核桌面、开始菜单和已有每日扫描任务。升级期间保留原任务参数与启用状态。安装或验收失败时，脚本恢复切换前的程序与快捷方式。

日志、安装包、原程序和快照备份按运行编号留在 `%LOCALAPPDATA%\DiskSense\upgrades`。手动回退也先用当前快照库的副本验收旧程序，成功后只切换程序；设置、快照和审计继续使用当前数据。安装中的规则随本次源码更新，旧规则可从程序备份找回。设置页与 `disksense --version` 显示本机构建号，发布版本仍用于检查 GitHub 更新。

## 构建与运行

需要 .NET 10 SDK（Windows）。

```powershell
dotnet build DiskSense.slnx
dotnet test tests/DiskSense.Core.Tests/DiskSense.Core.Tests.csproj

pwsh -File tools/publish.ps1        # 自包含发布到 publish/
pwsh -File tools/build-installer.ps1 -SkipPublish   # 生成 dist\DiskSense-<版本>-setup.exe
publish\DiskSense.App.exe           # GUI
publish\disksense.exe volumes       # CLI
publish\disksense.exe scan C:\ --incremental
publish\disksense.exe scan C:\ --incremental --verbose   # 增量诊断（初筛/重扫/疑似跨源偏差/USN 模式）与回退原因
publish\disksense.exe scan C:\ --incremental --save --quiet   # 定时任务用：无输出，失败退出码 2
pwsh -File tools/schedule.ps1 install   # 注册每日 03:00 计划任务（status / remove）
publish\disksense.exe suggest
```

CLI 子命令：`volumes` / `scan` / `analyze` / `suggest` / `clean` / `snapshots`。

## 目录

```
src/DiskSense.Core         核心库（零 UI 依赖）：扫描、归因、规则、安全、清理、快照、treemap 布局
src/DiskSense.Cli          CLI（disksense）
src/DiskSense.App          WPF 界面
src/DiskSense.ElevatedHelper  UAC 提权助手（逐条目过 Guard）
rules/                     清理规则 YAML
tests/DiskSense.Core.Tests 单元/集成测试
tools/                     打包、安装验收、本机升级与计划扫描脚本
installer/                 Inno Setup 脚本（DiskSense.iss）
.github/workflows/          CI（push/PR 构建+测试）与 tag 自动 Release
docs/                      设计文档、发布检查单
```

## 许可

DiskSense 源码按 [MIT 许可证](LICENSE) 发布。
