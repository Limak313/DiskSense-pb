# DiskSense 开发说明

DiskSense 是 Windows x64 磁盘占用分析与清理工具，使用 .NET 10、WPF 和 SQLite。入口是 `DiskSense.slnx`。

- `src/DiskSense.Core` 实现扫描、快照、规则、删除安全校验和占用核查。
- `src/DiskSense.App` 是 WPF 界面，`src/DiskSense.Cli` 是命令行入口。
- `src/DiskSense.ElevatedHelper` 仅处理编译内置的管理员动作，调用方与助手通过一次性本机管道核对进程。
- `rules` 存放 YAML 清理规则，`tests/DiskSense.Core.Tests` 存放单元与集成测试。

在 Windows 上使用 .NET 10 SDK 构建和测试：

```powershell
dotnet build DiskSense.slnx
dotnet test tests/DiskSense.Core.Tests/DiskSense.Core.Tests.csproj --no-build --blame-hang --blame-hang-timeout 150S
```

- 所有文件删除须匹配规则并通过 `Safety/Guard.cs`，默认回收站，删除前复核路径与父级重解析点。系统组件维护走 Windows 官方命令。
- 清理建议须实时评估。读取快照只影响分析。扫描或聚合口径变化时更新 `Snapshots/ScanSemantics.cs`，否则旧快照可能被错误当成可比基底。
- 目录遍历须防止穿透重解析点。目录树与空间地图的排序、索引和布局在后台处理。
- 删除验收只使用自建测试目录，GUI 测试可用 `DISKSENSE_SETTINGS`、`DISKSENSE_SNAPSHOT_DB` 和 `DISKSENSE_AUDIT_DIR` 隔离数据。安装验收使用 `tools/cap-installer.ps1`，自动分配独立的安装标识。
