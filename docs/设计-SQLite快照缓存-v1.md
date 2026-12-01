# DiskSense「SQLite 快照缓存」v1 设计方案

> 状态：已批准实施（2026-11-05，用户确认）。
> 来源：规划师 run b44c74df 方案，实施时如有偏差记入文末「实施修正记录」。

## 1. 目标与非目标

**目标**：扫描结果入库、可载入还原为 `ScanResult`，为后续增量重扫预留结构与数据通道；CLI 与 GUI 均可消费。

**非目标**：不做增量重扫本身（v2）；不做 USN/MFT 对账、SQLite 快照以外的缓存格式；**清理链路（suggest/clean）不接入快照**——已验证 `CmdSuggest`/`CmdClean` 与 GUI 建议页走 `RuleEngine` 现场评估，与 `ScanResult` 无关（src/DiskSense.Cli/Program.cs、src/DiskSense.App/ViewModels/MainViewModel.cs），保持不变，这是安全底线：删除的数据源永远是现场状态。

## 2. 前提与假设（读码确认）

- `ScanResult` = 目录树（`DirNode`：Direct*/聚合统计 + reparse/inaccessible/cloud 标志）+ `TopFiles`（仅 ≥ 阈值明细）+ `ExtensionStats` + 计数器（src/DiskSense.Core/Models/ScanResult.cs）。**不存在全量文件清单**——快照 v1 忠实持久化这个形态，不虚构文件级数据。
- `Scanner` 的目录树父节点先于子节点创建（Scanner.cs `GetOrCreate`）——`dir_id` 按 DFS 前序编号即可保证父先于子。
- `publish.ps1` 为目录式自包含发布（非单文件），原生库 `e_sqlite3.dll` 会自动落目录，无打包风险。
- 数据目录约定：`%LOCALAPPDATA%\DiskSense\audit`（AuditLog.cs）；Core 仅依赖 YamlDotNet；`VolumeInfo` 无卷序列号字段。
- `DirNode` **没有目录 mtime**；但扫描枚举的 `Entry` 已采集目录条目的 `ModifiedUtc`，只是 `GetOrCreate` 未传入——补传是小改。
- TFM 统一 net10.0-windows（Directory.Build.props）。

## 3. 总体形态

- 单库：`%LOCALAPPDATA%\DiskSense\cache\snapshots.db`，WAL 模式，`busy_timeout=5000`。盘符即卷身份（`volumes` 表按 `root_path` 唯一），卷序列号存在快照行上做失效校验。
- 保存 = 单事务原子提交（取消/异常整体回滚，不留半快照）；载入 = 按 dir_id 顺序流式重建树，O(n)。
- 增量基础三件套：目录 mtime 入库、`file_records` 表预建、`ScanOptions.FileSink` 流式通道（默认关，`disksense scan --ledger` 开启）。

## 4. Schema（v1）

```sql
PRAGMA journal_mode = WAL;

CREATE TABLE schema_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL); -- schema_version=1

CREATE TABLE volumes(
  volume_id INTEGER PRIMARY KEY,
  root_path TEXT NOT NULL UNIQUE,          -- "C:\" 展示根（盘符即身份）
  label TEXT);

CREATE TABLE snapshots(
  snapshot_id INTEGER PRIMARY KEY,
  volume_id INTEGER NOT NULL REFERENCES volumes(volume_id),
  created_utc TEXT NOT NULL,
  kind TEXT NOT NULL DEFAULT 'full',       -- full（incremental 留给 v2）
  root_path TEXT NOT NULL,
  cluster_size INTEGER NOT NULL, workers INTEGER NOT NULL, elapsed_ms INTEGER NOT NULL,
  total_logical INTEGER NOT NULL, total_allocated INTEGER NOT NULL,
  file_count INTEGER NOT NULL, dir_count INTEGER NOT NULL,
  scanned_dir_count INTEGER, inaccessible_count INTEGER, reparse_count INTEGER, cloud_file_count INTEGER,
  was_cancelled INTEGER NOT NULL DEFAULT 0,
  scanner_version TEXT NOT NULL,           -- 扫描语义版本（ScanSemantics.Current，形如 scan.2；与程序集版本无关）
  large_file_threshold INTEGER NOT NULL, top_file_count INTEGER NOT NULL,
  serial_number TEXT,                      -- 卷序列号，失效校验用
  total_bytes INTEGER, free_bytes INTEGER, -- 保存时卷容量（过时检测用）
  has_ext_stats INTEGER NOT NULL DEFAULT 1,
  ledger_enabled INTEGER NOT NULL DEFAULT 0, file_records_count INTEGER);

CREATE TABLE dirs(
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
  dir_id INTEGER NOT NULL,                 -- DFS 前序（父先于子），卷根=1
  parent_dir_id INTEGER,                   -- 卷根为 NULL
  name TEXT NOT NULL, path TEXT NOT NULL,  -- path 冗余存全路径，便利查询
  direct_logical INTEGER NOT NULL, direct_allocated INTEGER NOT NULL,
  direct_files INTEGER NOT NULL, direct_dirs INTEGER NOT NULL,
  tree_logical INTEGER NOT NULL, tree_allocated INTEGER NOT NULL,
  tree_files INTEGER NOT NULL, tree_dirs INTEGER NOT NULL,
  is_reparse INTEGER NOT NULL, is_inaccessible INTEGER NOT NULL, has_cloud INTEGER NOT NULL,
  modified_utc INTEGER,                    -- 目录 mtime：增量 v2 的初筛依据
  PRIMARY KEY(snapshot_id, dir_id));

CREATE TABLE top_files(                    -- FileItem 全量（≥阈值），载入时重放 TopN
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
  dir_id INTEGER NOT NULL, name TEXT NOT NULL,
  logical_size INTEGER NOT NULL, allocated_size INTEGER NOT NULL,
  modified_utc INTEGER NOT NULL, attributes INTEGER NOT NULL,
  is_cloud_placeholder INTEGER NOT NULL,
  PRIMARY KEY(snapshot_id, dir_id, name));

CREATE TABLE ext_stats(
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
  ext TEXT NOT NULL, files INTEGER NOT NULL, logical_size INTEGER NOT NULL,
  PRIMARY KEY(snapshot_id, ext));

CREATE TABLE file_records(                 -- v2 增量用；v1 建表，仅 --ledger 时写入
  snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
  dir_id INTEGER NOT NULL, name TEXT NOT NULL,
  size INTEGER NOT NULL, allocated INTEGER NOT NULL, mtime INTEGER NOT NULL,
  attributes INTEGER NOT NULL, is_cloud INTEGER NOT NULL,
  PRIMARY KEY(snapshot_id, dir_id, name)) WITHOUT ROWID;
```

不在快照里存规则命中：suggest 永远现场评估，存了必然过期。

## 5. 钩子位置

| 位置 | 改动 |
|---|---|
| `src/DiskSense.Core/DiskSense.Core.csproj` | 加 `Microsoft.Data.Sqlite`（10.x，版本实施时定） |
| 新增 `src/DiskSense.Core/Snapshots/` | `SnapshotStore`（Save/Load/List/Prune/Validate）、`SnapshotSchema`（建库/版本/损坏自愈）、`SnapshotPaths`（cache 目录，仿 AuditLog） |
| `src/DiskSense.Core/Models/DirNode.cs` | 加 `DateTime? ModifiedUtc`（internal set） |
| `src/DiskSense.Core/Scanning/Scanner.cs` | `GetOrCreate` 增传 `entry.ModifiedUtc`；文件分支加 `options.FileSink?.Emit(...)`（接口判空，零开销路径） |
| `src/DiskSense.Core/Models/ScanOptions.cs` | 加 `IFileRecordSink? FileSink`（新接口 + FileRecord record） |
| `src/DiskSense.Core/Native/NativeMethods.cs` | 加 `GetVolumeInformationW` 取卷序列号（仿现有 `GetClusterSize`） |
| `src/DiskSense.Cli/Program.cs` | `scan` 加 `--save`/`--ledger`；新增 `snapshots` 动词；`analyze` 加 `--from-snapshot` |
| `src/DiskSense.App/ViewModels/MainViewModel.cs` | `ScanAsync` 成功后后台保存；`Loaded`/换卷时查最新快照并提供载入；扫描渲染抽成公共方法供载入复用 |

## 6. CLI / GUI 交互

**CLI**（沿用现有 switch+手写解析风格）：
- `disksense scan C:\ --save`：扫描后保存快照并打印 `快照 #12 已保存（…）`；`--ledger` 同时写 `file_records`（隐含 --save）。
- `disksense snapshots list [盘符]` / `snapshots show <id>` / `snapshots prune [--keep N] [--yes]`（无 `--yes` 需确认——删除动作）。
- `disksense analyze C:\ --from-snapshot latest|<id>`：跳过扫描直接出分类报告；找不到有效快照时报错并提示现场扫描。
- `suggest`/`clean` 不加快照参数。

**GUI**：
- 扫描成功且未取消 → 后台自动保存（失败仅记日志与状态栏附注，不打断主流程）。
- `Loaded()` 与换卷时查该卷最新快照：状态栏显示「上次扫描：x 天前（快照 #n）」，提供「载入快照」按钮；载入后走与扫描完成完全相同的渲染链。
- 快照界面上强制显示时间与「可能过时」标记；快照管理列表页（逐条删除）放 v1.1。

## 7. 失效策略

载入时逐项判定，返回 `valid / stale(原因) / invalid(原因)`：
1. **结构失效（invalid）**：`schema_version` 不匹配（v1 无迁移，直接拒绝）；`root_path` 不匹配；卷序列号非空且不同（盘被重装/克隆）。
2. **语义变更（stale，警告可载入）**：`scanner_version` 与 `ScanSemantics.Current` 不同——扫描算法语义（如 reparse 处理、云占位符判定、聚合口径）可能变化。该值独立于程序集版本：2026-11-14 之前取程序集版本且仓库未设 `<Version>`，恒为 `1.0.0`，等于没有这道检查。
3. **时效（stale）**：`created_utc` 距今 > 7 天；或当前卷 `free_bytes` 与快照记录偏差 > 总容量 5%（空间剧变提示）。
4. **完整性**：仅单事务提交，天然无半快照；打开库遇到损坏异常 → 改名 `snapshots.db.corrupt-<ts>` 留档并重建空库（缓存可牺牲），不做定期 integrity check。
5. **保留**：每次成功保存后按卷 prune，当前默认保留最近 8 份（2026-11-27 由 3 调整，配合 B2 差异链 7 层），级联删除子表行。

## 8. 分步实施清单

| # | 做什么 | 验收 |
|---|---|---|
| S1 | 引包+建 Snapshots 骨架与建库 | 构建 0 错；新库两次 init 不炸、schema_version 写入 |
| S2 | Scanner 打点：DirNode.mtime、FileSink 接口与 emit | 既有 82 测试零回归；无 sink 时行为与基线一致 |
| S3 | `SnapshotStore.SaveAsync`：树+明细+统计单事务入库，存后 prune | T2 RoundTrip 绿 |
| S4 | `LoadAsync`+失效判定+List/Prune | T3/T4/T6 绿；载入结果通过 RoundTrip 反向断言 |
| S5 | CLI：`--save/--ledger`、`snapshots`、`analyze --from-snapshot` | 真实卷：scan --save → snapshots list → analyze --from-snapshot latest 输出与现场扫描一致 |
| S6 | GUI：自动保存+载入+渲染公共化 | 载入快照后汇总行与扫描一致 |
| S7 | 测试补全 | `dotnet test` 全绿（82+N） |
| S8 | 发布链路验证与使用说明更新 | `publish\disksense.exe snapshots list` 可用；产物含 e_sqlite3.dll |

## 9. 测试清单（tests/DiskSense.Core.Tests，新增 Snapshot*Tests.cs）

- T1 建库幂等与 schema_version 写入。
- T2 RoundTrip：多级目录/reparse/inaccessible/cloud 标志/大文件/扩展名统计的 ScanResult → Save → Load，断言树形、统计字段、标志位、TopFiles 重放（含 TopN 截断）、ExtStats、计数器。**核心测试**。
- T3 失效判定：序列号不匹配→invalid；scanner_version 不同→stale；超 7 天→stale；free_bytes 偏差→stale。
- T4 Prune：5 份保 3 删最旧；FK 级联清子表。
- T5 Ledger：开启 sink 后 file_records 行数==文件数、可按 dir 读出。
- T6 损坏库：垃圾字节 → 重建空库不抛。
- T7 并发：双连接同时 Save → 一成一忙，无死锁。
- T8 路径边界：深路径/Unicode/卷根空名。
- T9 性能哨兵（`[Trait("Category","Perf")]`）：数万目录行 Save+Load 宽松预算，作回归哨兵不作门禁。
- T10 卷序列号：对 C:\ 取号不抛且格式合法（弱断言，机器相关）。

## 10. 风险取舍

- **R1 保真 vs 体积**：v1 只存「聚合+大文件明细」（忠实于 ScanResult），全量 ledger 默认关。体积估算：10 万目录 ≈ 10–15MB；ledger 开启时 100 万文件 ≈ +150–250MB。
- **R2 载入失真**：TopFiles 用 `ORDER BY logical_size DESC LIMIT top_file_count` 重放，与扫描 bag 排序同源；T2 钉死。
- **R3 原生库发布失败**：备选路线——`Microsoft.Data.Sqlite.Core` + 显式 `SQLitePCLRaw.bundle_e_sqlite3`；再退 winsqlite3。切换点在 S1，不影响 schema。
- **R4 过期快照误导清理**：建议/清理永远现场评估（本方案不接入）；快照 UI 强制显示时间与 stale 标记。
- **R5 并发写冲突**：WAL+busy_timeout，忙时放弃保存并记日志（缓存语义，可牺牲）；读不阻塞。
- **R6 目录 mtime 语义缺口**：目录 mtime 不传播孙辈变化——v1 仅作展示与 v2 初筛，注释明确不作正确性保证。
- **R7 Core 引入第二个包依赖**：SQLite 属存储能力，不破坏「零 UI 依赖」定位。

## 11. 拍板记录（2026-11-05，按默认执行）

1. GUI 自动保存默认开（可关）；CLI 仅显式 `--save` 才写库。
2. 保留份数：当前默认每卷 8 份（2026-11-27 由 3 调整），可 `prune --keep N` 覆盖。
3. scanner_version 不匹配：stale 警告，允许载入。
4. `dirs.path` 冗余列：保留（≈ +8MB/10 万目录，换查询与调试便利）。
5. GUI 设置持久化：新建 `%LOCALAPPDATA%\DiskSense\settings.json`（仅 AutoSnapshot 一项）。
6. 包版本：实施时固定并写 csproj 注释。**2026-11-14 核对 + 同日升级**：全部 `PackageReference` 均为固定版本（无 `*`/浮动区间）。当日核对后集合 = Core `YamlDotNet 18.1.0`（17.0.0 升大版本，仅用 `DeserializerBuilder`+`CamelCaseNamingConvention`）+ `Microsoft.Data.Sqlite 11.0.0`（**2026-11-14 由 10.0.14 升上来**，传递 `Microsoft.Data.Sqlite.Core 11.0.0` / `SQLitePCLRaw.bundle_e_sqlite3 3.0.5`，原生库 `e_sqlite3.dll` 1.88MB）；App `CommunityToolkit.Mvvm 8.4.2`；Tests `Microsoft.NET.Test.Sdk 17.14.1` + `xunit 2.9.3` + `xunit.runner.visualstudio 3.1.1`。同日核验：`dotnet list package --include-transitive` 无版本漂移、`--vulnerable` 无已知漏洞、升级后 144 测试两轮全绿、真机 681MB 快照库只读正常、`publish/` 重出后 CLI（volumes/snapshots list）与 GUI 启动均通过。**升级踩坑**：`dotnet publish -o` 配合 csproj 的 `CopyToOutputDirectory="PreserveNewest"` 会按时间戳跳过"更旧"的新依赖，`publish/` 残留 `SQLitePCLRaw 2.1.13` 导致运行时 `SqliteConnection` 类型初始化抛异常；已在 `tools/publish.ps1` 开头改为先清空输出目录。**仍未升的大版本**：`Microsoft.NET.Test.Sdk` 18.12.0、`xunit.runner.visualstudio` 4.0.1（xunit v3 线，需整体迁移）——跨大版本要单独迁移并全量回归。**2026-11-27 测试栈迁移完成**：`Microsoft.NET.Test.Sdk 18.12.0` + `xunit.v3.mtp-off 4.0.3` + `xunit.runner.visualstudio 4.0.1`，测试项目改为 Exe，269 测试 3 轮全绿。**此后以各 csproj 为准，本行仅作审计锚点。** **2026-11-14 复核（逐项对照 3 个 csproj 与 `dotnet list package --include-transitive`）：上述六条直接依赖与传递链（`Microsoft.Data.Sqlite.Core 11.0.0`、`SQLite 3.53.4`、`SQLitePCLRaw.core/batteries_v2/provider.e_sqlite3/config.e_sqlite3 3.0.5`、`xunit.abstractions 2.0.3` / `xunit.analyzers 1.18.0` / `xunit.assert|core|extensibility.* 2.9.3`）全部一致，无浮动版本、无漂移；`publish/` 里原生库仍是 `e_sqlite3.dll` 1,972,224 B（1.88MB），无 2.1.13 残留。唯一过时点是测试计数：上面的"144 测试两轮全绿"是升级当时（treemap 之前）的计数，现在是 **190 条**（全绿 1m52，2026-11-14 深夜新增 3 条快照删除/路径覆盖用例 + 8 条清理失败归类/重试边界用例）。**


## 实施修正记录

- 2026-11-05：snapshots 表增加 `has_ext_stats INTEGER NOT NULL DEFAULT 1`——区分「KeepExtensionStats=false 产生的 null」与「空统计」。
- 2026-11-05：dir_id 编号方式从「扫描创建序」修正为「DFS 前序」——并行扫描的创建序跨线程交错，DFS 前序同样保证父先于子且可从 Root 树确定性重放。
- 2026-11-05（实施完成）：①Save 为同步方法（SQLite 本地写快，GUI 用 Task.Run 包裹），非 SaveAsync；②卷序列号统一存 8 位大写十六进制串（X8），两侧按字符串比对；③快照头 root_path=扫描根路径（非卷根），最新快照按「卷+扫描根」双重过滤，路径身份比较去尾分隔符+忽略大小写；④新增 PruneAll（全卷 prune，CLI prune 无盘符时用）；⑤--ledger 流水在内存缓冲后随单事务落库（100 万文件 ≈ 150–250MB 内存，R1 已接受）；⑥Microsoft.Data.Sqlite 参数传 null 需显式 DBNull.Value（否则 "Value must be set"）；⑦实测：103 测试全绿，真实 C:\ 卷（85.6 万文件）GUI 自动保存+载入渲染通过，publish 产物含 e_sqlite3.dll。
- 2026-11-14（保留策略的两个坑，实测补上）：①**子目录扫描不能落快照**。`Save` 的 `root_path` 存的是扫描根，但 `volume_id` 按卷根归组，prune 也按卷保留——于是 `scan D:\某个子目录 --save` 会写进「D: 卷」并参与保留策略，连写三次就把整卷真实快照全挤掉（当天实测：D: 的 440GB/#36、#33、#20 三条被三条 8KB 的子目录快照顶掉，只能整卷重扫恢复）。现由 `SnapshotSavePolicy.Auto` 的 `RequireVolumeRoot=true` 拦住：`Save` 抛 `InvalidOperationException`，CLI 打印「跳过保存：--save 只对卷根生效」。**`Save` 不传 policy 时语义不变**（测试与显式保存照旧允许任意根），审计锚点仍以代码为准。
- 2026-11-14：**近重复全量抑制**（`SnapshotDedupePolicy.Auto`，仅自动保存启用）。窗口 10 分钟、占用差 ≤0.1%（8MiB 地板）、文件数差 ≤0.1%（32 地板），且要求同卷、同 `scanner_version`、同 `has_ext_stats`/`ledger_enabled`、非取消——命中就沿用已有快照（`SnapshotSaveInfo.Deduped=true`，一行不写）。起因：真机出现过相隔 61 秒、总量差 3.6MB 的两份全量快照（#37/#38），纯属重复。实测 D: 卷连续两次 `scan --save`，第二次输出「跳过重复保存」。
- 2026-11-14（v1.1 快照管理页）：补 `SnapshotStore.Delete(long)`（单条 DELETE，子表 `ON DELETE CASCADE`；不做"删基底就禁"——`Load` 只读该快照自己的行，基底不存在不影响可读性，只在删除确认里提示链深/溯源会断）。`SnapshotPaths.DefaultDbPath` 增加 `DISKSENSE_SNAPSHOT_DB` 覆盖，仅用于把 GUI/CLI 的写操作导向库副本。CLI 相应补 `snapshots delete <id> [--yes]`。
