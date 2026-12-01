# 设计 · MFT/USN 增量 v3（B1a 并集 + 目录改名快路径）

> 状态：第一阶段（并集）2026-11-24 已实现；同日追加目录改名快路径（仍为 `scan.3`）。
> `ScanSemantics` 由 `scan.2` 升至 `scan.3`（B1a 的口径变化）；改名优化只改增量路径复用方式，
> 不改变全量扫描/快照内容语义，因此不再单独 +1。
> 仍未做的后续阶段（用 journal 取代 mtime、MFT 全枚举）见 §7。

## 1. 要解决的问题

v2 增量只靠**目录 mtime** 判断是否重扫。这在 NTFS 上有一个系统性缺口：

- 修改一个**已存在**文件的内容（尤其是大小变化），更新的是文件自身的 mtime；
- 父目录的 mtime **不变**（目录 mtime 只在目录项增删/改名时更新）；
- 于是 v2 会把该目录判为"未变更"，直接复用基底里的旧文件尺寸/大小，**直到下一次全量**才纠正。

清理建议永远现场评估，所以这个缺口不影响删除安全；它影响的是"空间分析/地图看到的数字"。
用户把快照当"上次扫描的基准"对比时，这类陈旧数字最容易被当成 bug。

## 2. 方案：USN journal 变更集 ∪ mtime 初筛

第一阶段**不替换** mtime，只做并集：

1. 每次全量/增量落库时写入 **USN 检查点**：`(JournalId, NextUsn)`，取在**扫描开始前**。
   - 扫描期间发生的变更会被下一次重新读到（只多扫、不丢扫）。
2. 下次增量以基底检查点为起点，用 `FSCTL_QUERY_USN_JOURNAL` 校验 journal 身份，
   用 `FSCTL_READ_USN_JOURNAL` 读 `[检查点, 当前 NextUsn)` 的记录。
3. 记录只提供 `(FRN, ParentFRN, Name, Reason)`，没有完整路径。用 `OpenFileById(ParentFRN)`
   + `GetFinalPathNameByHandle` 把**父目录 FRN** 解析成路径（按 FRN 去重后缓存）。
4. 解析出的目录路径与 v2 初筛取并集：命中即强制重扫（`IncrementalScan.Scan` 的
   `forcedRescanDirs`），mtime 判定继续负责增删/改名/新子树。
5. 落库时把本次的检查点写进新快照，供下一次使用。
   - **只有 `exact` 模式才推进检查点**；`compat` 模式原样沿用基底检查点，
     这样"长期以普通权限运行、某天提权"不会把中间那段 journal 窗口永久跳过
     （窗口过大时由积压上限触发一次全量）。

为什么只解析父目录而不是文件：增量树的最小重扫单位是目录；把父目录放进变更集，
该目录的直接层清单会重新枚举，文件的新尺寸自然被读进来。解析文件 FRN 再定位到其
当前路径对"目录内一个文件变了"没有额外收益，却要为每个文件各开一次句柄。

### 2.1 目录改名快路径（rename 只改路径）

没有快路径时，`RENAME_OLD_NAME + RENAME_NEW_NAME` 也能算对：旧父目录 mtime 变化被重扫，
新名字不在基底里 → 当成新目录整树重扫。代价是**改名一个目录 = 重扫整棵子树**。

快路径把同 FRN 的两条记录配对（USN 里先 old 后 new，字段带旧/新父 FRN、旧/新名字）：

1. 旧路径 = 旧父目录（`OpenFileById` 解析）+ 旧名；新路径 = 新父目录 + 新名。
   两条父 FRN 都已在前面的"按父 FRN 解析"里处理，解析不全直接回退全量，不会出现半条映射。
2. 只接受**目录**（`USN_RECORD.FileAttributes & FILE_ATTRIBUTE_DIRECTORY`）且旧/新路径都在扫描根下；
   文件改名/移动交给父目录重枚举（父目录本来就要扫，收益为零）。
3. `IncrementalScan` 在初筛前把基底目录路径按映射重写：旧子树 → 新子树，目录身份（dir_id）不变。
   改名顶层清空 `ParentDirId`，改由新父目录的清单/显式挂接重建父链（跨父目录移动也不会挂回旧父）。
   其子目录的 `ParentDirId` 不变，`file_records` 仍按 dir_id 批量复制。
4. 嵌套/链式改名：同时改名 A→D 与 A\B→D\C 时，映射是 `A→D` 与 `D\B→D\C`（读 journal 时
   父路径已是 D）；`Remap` 按最长前缀迭代到稳定，能把基底 `A\B` 收到 `D\C`。
5. 保守闸：映射后路径撞车、改名顶层的新父目录不在基底/不是根，就整批放弃优化退回常规重扫。
   改名后子树内又被改的文件仍由 USN 强制集补扫（强制路径会先按映射归一化到新路径）。

**明确不做**：文件 rename 不走快路径；"父目录也改名导致旧父路径解析不到基底"的复杂组合
只丢优化、不丢正确性（走常规重扫）。

## 3. 安全与权限边界

- **只读**：`UsnVolume` 只用 `GENERIC_READ`（失败再退 `FILE_READ_ATTRIBUTES`）打开卷、只发两个
  `FSCTL_*` 查询/读取；不写 journal、不删除、不改文件。清理链路与 Guard 完全不受影响。
- 打开卷句柄必须带 `FILE_FLAG_BACKUP_SEMANTICS`；不带时即使 `DesiredAccess=0` 也会
  `ERROR_ACCESS_DENIED`（2026-11-24 本机实测，fsutil 能查也是因为这个标志）。
- 权限分层（本机实测）：**查询 journal（JournalId/FirstUsn/NextUsn）普通权限即可**；
  **读取记录需要管理员**（`FSCTL_READ_USN_JOURNAL` 返回 Win32 5）。因此非管理员下
  检查点能正常落库，但下一次增量读不到记录，自动降级为 mtime 兼容模式并写明 Win32 5。
- 非 NTFS 卷在资格闸就被拒绝（`NonNtfs`），不会进入 journal 读取。
- UNC/设备路径到不了这里：快照只按本地卷根保存（`SnapshotSavePolicy.Auto` 的卷根约束）。

## 4. 回退规则（宁可全量，不 silently 漏）

| 情况 | 判定 | 处理 |
| --- | --- | --- |
| 卷句柄打不开 / 无管理员 | `Unavailable` | mtime 兼容模式，继续增量 |
| 卷没有启用 journal | `JournalMissing` | mtime 兼容模式 |
| 读取中途 Win32 失败 | `Error` | mtime 兼容模式 |
| JournalId 与基底不一致（删除/重建/格式化） | `JournalReset` | **回退全量** |
| 检查点早于 `FirstUsn`（journal 截断）或晚于 `NextUsn`（卷回滚） | `JournalReset` | **回退全量** |
| 积压记录 > 1,000,000 条 | `TooManyRecords` | **回退全量** |
| 有记录但父 FRN 解析不全（目录已删/权限） | `JournalResolutionIncomplete` | **回退全量** |

"解析不全 → 全量"是刻意保守：漏一个目录就可能把这期间的尺寸变化永久带进后续增量链。
积压上限同样是安全阀——积压过大时逐条解析的成本和漏读风险都不值得省一次全量。

## 5. 快照库变更（schema v3）

`snapshots` 新增两列（可空）：`usn_journal_id INTEGER`、`usn_next_usn INTEGER`。

- 老库自动 `ALTER TABLE` 迁移；旧行两列为 NULL。
- 语义版本同时升到 `scan.3`：旧快照本来就会被资格闸拒绝，列空是双保险。
- 检查点为 NULL 时不会导致"永远全量"：增量仍按 mtime 兼容模式工作（这一条对
  非管理员用户很重要，不能因为读不到 journal 就把增量功能废掉）。

## 6. 诊断

`IncrementalDiagnostics` 追加：

- `UsnMode`：`exact`（journal 生效）/ `compat`（降级，仅 mtime）；
- `UsnRecordsRead`：本次读到的记录条数；
- `UsnChangedDirs`：解析出的、位于扫描根下的变更目录数；
- `UsnForcedDirs`：本来按 mtime 会复用、被 USN 强制重扫的目录数；
- `UsnRenamedDirs`：通过 rename 映射整棵复用的目录改名顶层数（子树里的每个目录都计入复用，
  不重复计入强制/重扫）。

CLI `scan --incremental --verbose` 打印一行 `USN: 精确模式…`（含改名复用数）或 `USN: 不可用…`；
GUI 状态栏的增量摘要（provenance）里带同样的模式文字，有改名时追加「改名复用 N 棵子树」。

## 7. 未做与理由（后续阶段）

1. **rename 只改路径不重算大小**：已实现（2026-11-24，§2.1）。目录改名按 FRN 配对还原旧/新路径，
   整棵子树复用；文件改名不做（父目录反正要重扫）。仍有限制：父目录本身也改名导致"旧父路径"
   解析不到基底时，该次改名只丢优化、退回常规重扫；改名后子树内的内容变化仍需 journal 强制集兜底，
   所以**不能用 rename 快路径替代强制集**。
2. **用 journal 取代 mtime**：journal 只在"检查点之后"可信；快照链可能跨越 journal 重建，
   且非管理员用户全程不可用。mtime 是永远可用的兜底，保留并集语义更稳。
3. **MFT 全量枚举（FSCTL_ENUM_USN_DATA）**：本阶段不需要全卷 FRN→路径表；
   `OpenFileById` 按需解析父目录，几百到几千个变更目录的代价远低于枚举整张 MFT。
4. **USN_RECORD_V3（ReFS）**：当前只解析 V2；ReFS 记录被跳过（非 NTFS 卷资格闸已拒绝增量）。

## 8. 验收

- 合成 `USN_RECORD_V2` 缓冲区解析：FRN/父 FRN/原因/文件名/长度边界（`SnapshotUsnTests`）。
- 非管理员：`TryOpen`/`Query`/`Read` 全程不抛异常，读到空集时状态为 `Ok`。
- 检查点落库与回读：`Save(..., usnCheckpoint:)` → `GetLatestIncrementalBase` 字段一致。
- **内容变大但目录 mtime 不变**：不注入 USN 变更集时增量复用旧尺寸（复现 v2 缺口）；
  注入命中目录后强制重扫拿到新尺寸，且 `UsnMode=exact`、`UsnForcedDirs≥1`。
- **目录改名快路径**（`SnapshotRenameTests`）：
  - 旧/新记录配对 + 嵌套改名 `A→D`、`D\B→D\C` 的两跳重写；
  - 文件改名/移出根被忽略；映射后撞车整批拒绝；
  - 改名后整棵子树复用：只枚举根（部分卷上改名会推目录自身 mtime，允许再扫顶层一次），
    绝不枚举 `sub/deep`，且与改名后的现场全量在 `dirs` / `file_records` 上逐行等价；
  - 跨父目录移动只挂到新父目录一次，旧父目录无残留；
  - 改名后子文件内容变化：强制集按新路径命中，尺寸更新（快路径不吞掉内容变更）。
- 真实卷（subst 沙箱）：非管理员首次回退全量、二次增量显示
  `mtime 兼容（USN 不可用：…）`，schema v3 建库/落库正常。
- **管理员真实进程复核（2026-11-27，D: 上临时子目录，非 subst）**：
  - `UsnMode=exact`，读取 48 条真实 journal 记录 → 5 个变更目录；
  - 真实目录改名 `alpha→beta→other\beta`：`UsnRenamedDirs=1`，未变子树复用
    6 个目录，重扫 5 个目录（基底共 10 个）；
  - 内容变大但文件与目录 mtime 被恢复成基底值：`UsnForcedDirs=1`，
    证明 USN 强制集确实兜住了 mtime 看不出的内容变化；
  - `(JournalId, NextUsn)` 检查点由基底推进到增量快照；
  - 增量结果与同状态全量扫描在有效文件流水与目录树逐项相等（`filesEqual` /
    `dirsEqual` / `totalsEqual` 全部 true）。
  - 本轮发现并修复 `RENAME_OLD_NAME/NEW_NAME` 原因位误用（原为 `0x1/0x2`，
    实际为 `0x1000/0x2000`）；修复前真实 journal 的改名快路径从不触发。
  - 未在真实 D: 卷上执行 `fsutil usn deletejournal`（会删除整卷 journal，
    影响其它程序）；`JournalReset` 回退仍由合成/单元测试覆盖，未做真实删 journal 实测。
