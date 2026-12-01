# C4 大目录 UI 性能（目录树 + 空间地图）

日期：2026-11-24
状态：已实现并验收（提交待补）

## 1. 问题

百万文件扫描结果（`#87 C:` 1,168,575 文件 / 318,982 目录 / 180 GB）载入后：

- `TreeView` 已开虚拟化，但 `DirNodeVM.LoadChildren` 在 UI 线程同步排序并构造子节点 VM，单目录子项多时展开会冻结窗口；旧上限只有 500。
- 空间地图初次构建已在 `Task.Run`，但下钻/上钻/回根仍在 UI 线程调用 `TreemapModel.Build`；`SetTreemapFocus` 还在 UI 线程遍历当前焦点全部子目录建索引。大目录点击色块后会卡一下。
- 布局期间没有任何"正在计算"的提示，用户会以为点击没生效。

## 2. 实现

### 2.1 目录树分批填充

`src/DiskSense.App/ViewModels/MainViewModel.cs`

- 新增 `RangeObservableCollection<T>.AddRange`：一次 `Reset` 提交整批，避免逐项 `Add` 触发 N 次布局。
- `DirNodeVM`：
  - `MaxChildren = 20_000`（旧 500），`BatchSize = 2_000`。
  - `LoadChildrenAsync`：`Task.Run` 里按 `AllocatedSize` 降序排序、跳过 reparse point；UI 线程只 `Clear` 后接收每批 VM。
  - 每批之间 `YieldToUiAsync`（`Dispatcher.InvokeAsync` + `DispatcherPriority.Background`），让渲染/输入先跑。
  - `_loading` 防重入，`_loaded` 完成后置真；重复展开不重复构建。
- `MainWindow.xaml.cs` 的 `OnTreeItemExpanded` 改为 `async void` 并 `await LoadChildrenAsync()`；异常只写 Debug，不让单次展开打崩窗口。
- XAML 保持 `VirtualizingPanel.IsVirtualizing=True`、`VirtualizationMode=Recycling`，容器回收让 2 万个子项只保留可视区容器。

### 2.2 空间地图后台构图

- 新增 `TreemapFrame(Cells, Children)` 与 `BuildTreemapFrame(focus, known)`：在后台线程一次算出当前层色块列表和下钻索引字典。
- `ReportData` 增加 `TreemapChildren`；初次 `BuildReportData` 也走 `BuildTreemapFrame`，UI 线程不再遍历子目录。
- `SetTreemapFocus(focus, cells, children)` 只赋值，不再 `foreach focus.Children`。
- `ActivateTreemapCellAsync` / `TreemapUpAsync` / `TreemapResetAsync` 统一走 `NavigateTreemapAsync`：
  - `IsTreemapBusy` 防重复点击；
  - `TreemapSummary = "布局计算中…"`，`StatusText` 临时显示"空间地图布局计算中…"，完成后恢复原状态；
  - `_treemapNavVersion` 版本号：新的导航、重新扫描或载入快照会递增，旧任务回来发现版本不一致就丢弃，避免旧结果覆盖新焦点；
  - `Task.Run` 期间不碰 UI 对象，回 UI 线程后一次性提交。
- `RunScanAsync` / `ApplyReportData` 重置导航版本与 busy 状态，防止扫描切换后旧布局残留。

### 2.3 long-tail 折叠

`TreemapModel.DefaultMaxCells = 240` 未改；只画当前焦点直接子目录，小目录折叠为"其他 N 个目录"。既有测试
`Long_Tail_Is_Folded_Into_One_Aggregate_Cell`、`MaxCells_Not_Exceeded_For_Huge_Fanout` 继续通过。

## 3. 验收

环境：Windows 11，Debug 版 `DiskSense.App.exe`，快照 `#87`（C:，1,168,575 文件 / 318,982 目录 / 180 GB，库 `%LOCALAPPDATA%\DiskSense\cache\snapshots.db`）。

| 项目 | 结果 | 方法 |
|---|---|---|
| 目录树首屏 | **157 ms** 根节点首批子项可见；`C:\Users` 首批 **168 ms** | `tools` 外部 UIA 轮询，从 `Expand()` 到子项数量增加 |
| 大目录分批 | `C:\Windows\WinSxS` 29,941 个直接子目录；首批 2,000 个 **22 ms** 提交，20,000 个填完 **1.79 s** | 临时后台计时日志（分批让出 UI），验收后移除 |
| Treemap 构图 | 根层 11 色块 **1 ms**；`Users` 6 色块 **0 ms**；`用户目录` 69 色块 **0 ms** | 后台 `BuildTreemapFrame` Stopwatch |
| Treemap 交互 | 下钻 2 层、上钻 1 层、回卷根全部通过；悬停提示正常 | `交互验收` `ALL_PASS` |
| 内存峰值 | 峰值工作集 **533.8 MB**，稳定 504.6 MB，私有 424.5 MB，线程 56，句柄 689 | 载入 #87 并展开根/Users/Windows/WinSxS 后 `Get-Process` |
| 回归 | 构建 0 警告 0 错误；全量 **254** 测试通过（1 m 35 s） | `dotnet build DiskSense.slnx`；`dotnet test --blame-hang --blame-hang-timeout 150S` |


## 4. 已知边界

- 单个目录最多显示 20,000 个直接子目录（按体积取前 20,000）；更多子目录不进入树，但空间地图与清理规则仍按完整聚合计算。上限是 UI 保护，不是数据截断。
- 20,000 个子项全部填完约 1.8 s，期间分批提交，首批 22 ms 可见；滚动时 WPF 容器回收，但极端快速拖动仍可能有轻微布局开销。
- 空间地图只对当前焦点层构图；跨层（如下钻到 30 万子目录的目录）构图仍以后台线程完成，UI 不阻塞，但等待期间显示"布局计算中"。
- 本验收用真实快照替代计划中的"100 万文件沙箱"；沙箱只生成目录骨架，无法覆盖真实文件大小分布，真实快照更有代表性。
