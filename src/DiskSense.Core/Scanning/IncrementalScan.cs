using System.Collections.Concurrent;
using System.Diagnostics;
using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Scanning;

/// <summary>基底目录条目（来自快照库 dirs 行；Path 为展示路径）。</summary>
public sealed record DirReuseInfo(
    long DirId,
    long? ParentDirId,
    string Path,
    DateTime? ModifiedUtc,
    bool IsInaccessible,
    bool IsReparsePoint);

/// <summary>基底目录的直接层复用数据（直接统计 + 直接层云标记 + 大文件明细）。</summary>
public sealed record DirReuseData(
    long DirectLogical,
    long DirectAllocated,
    long DirectFiles,
    long DirectDirs,
    bool DirectHasCloud,
    IReadOnlyList<ReuseFile> LargeFiles);

/// <summary>基底大文件明细（top_files 行）。</summary>
public sealed record ReuseFile(
    string Name,
    long LogicalSize,
    long AllocatedSize,
    DateTime ModifiedUtc,
    FileAttributes Attributes,
    bool IsCloudPlaceholder);

/// <summary>增量重扫的基底数据源（Snapshots 层实现；Core 不依赖 SQLite）。</summary>
public interface IDirReuseSource
{
    /// <summary>基底全部目录（含卷根）。</summary>
    IReadOnlyList<DirReuseInfo> GetDirectories();

    /// <summary>取基底目录的复用数据；无效 dirId 返回 null。</summary>
    DirReuseData? GetReuseData(long dirId);

    long BaseSnapshotId { get; }

    DateTime BaseCreatedUtc { get; }
}

/// <summary>增量重扫产出：合并树 + 复用/重扫记账（供落库对账）+ 统计。</summary>
public sealed record IncrementalScanOutcome(
    DirNode Root,
    IReadOnlyDictionary<DirNode, long> ReusedBaseDirIds,
    IReadOnlyDictionary<DirNode, List<FileRecord>> RescanRecords,
    long ScannedDirCount,
    long InaccessibleCount,
    long ReparseCount,
    long CloudFileCountRescanned,
    int ScreenedDirs,
    int RescannedDirs,
    int ReusedDirs,
    TimeSpan Elapsed,
    int Workers)
{
    /// <summary>初筛实际比较的基底目录数（= ScreenedDirs，诊断用别名）。</summary>
    public int InitialFilterDirs => ScreenedDirs;

    /// <summary>被容差吸收的"疑似跨源偏差"目录数：mtime 有差异但不超过容差，按复用处理。</summary>
    public int SuspectedSkewDirs { get; init; }

    /// <summary>本次生效的容差（秒），已按 <see cref="ScanTuning"/> 夹取。</summary>
    public double MtimeToleranceSeconds { get; init; } = ScanTuning.DefaultMtimeToleranceSeconds;

    /// <summary>被 USN 变更集强制重扫、本来按 mtime 会复用的目录数（诊断用）。</summary>
    public int UsnForcedDirs { get; init; }

    /// <summary>通过 USN rename 映射整棵复用的目录改名顶层数（诊断用）。</summary>
    public int UsnRenamedDirs { get; init; }
}

/// <summary>
/// 快照增量重扫编排（设计见 docs/设计-快照增量重扫-v2.md）。
/// Phase A 初筛：并行 stat 基底目录（变更集 = mtime 不等/null/缺失/inaccessible）。
/// Phase B 枚举：根 + 变更目录 + 新发现子树，用与全量扫描相同的枚举核心。
/// 装配：枚举父用清单连边、复用父用基底连边，根可达性过滤孤儿，自底向上重算全树聚合。
/// 正确性边界（B1 就地改写等）见设计文档 §5；取消以 OperationCanceledException 传播（零落库）。
/// </summary>
public static class IncrementalScan
{
    public static IncrementalScanOutcome Scan(
        string rootPath,
        IDirReuseSource baseSource,
        ScanOptions? options = null,
        CancellationToken ct = default,
        IProgress<ScanProgress>? progress = null,
        IReadOnlySet<string>? forcedRescanDirs = null,
        IDirectoryRenameMap? directoryRenames = null)
    {
        options ??= new ScanOptions();
        var tolerance = ScanTuning.ClampMtimeTolerance(options.MtimeToleranceSeconds);
        var displayRoot = ScanRoot.Normalize(rootPath);
        var fsRoot = PathEx.ToExtendedPath(displayRoot);
        if (!Directory.Exists(fsRoot))
            throw new DirectoryNotFoundException($"目录不存在: {displayRoot}");
        uint cluster = NativeMethods.GetClusterSize(Path.GetPathRoot(displayRoot) ?? displayRoot);
        var stopwatch = Stopwatch.StartNew();

        var rawBaseDirs = baseSource.GetDirectories();
        var scopePrefix = Path.EndsInDirectorySeparator(displayRoot) ? displayRoot : displayRoot + '\\';
        if (rawBaseDirs.Any(dir => ScanRoot.StoredPath(dir.Path) is not { } path ||
            !(path.Equals(displayRoot, StringComparison.OrdinalIgnoreCase) ||
              path.StartsWith(scopePrefix, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("基底包含不在扫描范围内的目录");

        var renamedRootNewPaths = new Dictionary<long, string>();
        var baseDirs = rawBaseDirs;
        if (directoryRenames is { Count: > 0 })
            baseDirs = ApplyDirectoryRenames(rawBaseDirs, directoryRenames, displayRoot, renamedRootNewPaths);
        var baseByPath = new Dictionary<string, DirReuseInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in baseDirs)
            baseByPath[KeyOf(d.Path)] = d;

        long lastReportMs = -1000;
        void Report(long done, long total, string? current)
        {
            if (progress is null) return;
            var now = stopwatch.ElapsedMilliseconds;
            if (now - Interlocked.Read(ref lastReportMs) < 250) return;
            Volatile.Write(ref lastReportMs, now);
            progress.Report(new ScanProgress(done, 0, 0, current));
        }

        // ---------- Phase A 初筛 ----------
        var screen = new ConcurrentDictionary<long, (bool Rescan, bool Exists, bool Inaccessible)>();
        var screenMtime = new ConcurrentDictionary<long, DateTime?>();
        long screened = 0;
        long skewAbsorbed = 0;
        long forcedHits = 0;
        HashSet<string>? forced = null;
        if (forcedRescanDirs is { Count: > 0 })
        {
            forced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in forcedRescanDirs)
                forced.Add(KeyOf(directoryRenames?.Remap(f) ?? f));
        }
        Parallel.ForEach(baseDirs,
            new ParallelOptions { MaxDegreeOfParallelism = options.MaxWorkers, CancellationToken = ct },
            d =>
            {
                // 基值不可访问的目录恒重扫：ACL 变化不改变 mtime，若按 mtime 复用就会永久沿用
                // 旧视角（甚至因为 stat 失败被当成"已删除"而整棵子树消失，见 T-Inc19）。
                var current = TryGetDirMtimeUtc(d.Path);
                var decision = ScreenBaseDir(d.IsInaccessible, d.ModifiedUtc, current, tolerance);

                // USN 命中：文件内容改动只推文件 mtime、不推父目录 mtime，仅靠 mtime 会漏掉
                // 尺寸变化；日志里该目录的父 FRN 出现过，就对它强制重扫（并集，不是替代）。
                if (forced is not null && forced.Contains(KeyOf(d.Path)))
                {
                    if (!decision.Rescan) Interlocked.Increment(ref forcedHits);
                    decision = (true, decision.Exists, decision.Inaccessible);
                }

                screen[d.DirId] = decision;
                screenMtime[d.DirId] = current;
                if (IsAbsorbedSkew(d.ModifiedUtc, current, tolerance, decision.Rescan))
                    Interlocked.Increment(ref skewAbsorbed);
                var n = Interlocked.Increment(ref screened);
                Report(n, baseDirs.Count, $"初筛 {d.Path}");
            });

        // ---------- Phase B 枚举（迭代至闭合：变更目录 + 新子树） ----------
        // listing 记录：Ok（枚举成败）、IsReparsePoint（自身是否链接存根）、子项清单
        var listings = new ConcurrentDictionary<string, (bool Ok, bool IsReparse, List<Scanner.ScanEntry> Entries)>(
            StringComparer.OrdinalIgnoreCase);
        var reparseFlags = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var newDirMtime = new ConcurrentDictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
        var toScan = new ConcurrentQueue<string>();
        toScan.Enqueue(displayRoot); // 根恒重枚举（发现性起点）
        var rootKey = KeyOf(displayRoot);
        reparseFlags[rootKey] = baseByPath.GetValueOrDefault(rootKey)?.IsReparsePoint ?? false;
        foreach (var d in baseDirs)
        {
            if (!screen.TryGetValue(d.DirId, out var s) || !ShouldEnumerate(s)) continue;
            var key = KeyOf(d.Path);
            if (key.Equals(rootKey, StringComparison.OrdinalIgnoreCase)) continue; // 根只用绝对路径入队一次
            reparseFlags[key] = d.IsReparsePoint;
            if (d.IsReparsePoint)
            {
                // 链接存根：与全量扫描一致不穿透，空清单即计 0
                listings[key] = (true, true, []);
            }
            else
            {
                toScan.Enqueue(d.Path);
            }
        }

        long enumerated = 0;
        while (!toScan.IsEmpty)
        {
            var batch = new List<string>();
            while (toScan.TryDequeue(out var p))
            {
                if (!listings.ContainsKey(KeyOf(p))) batch.Add(p);
            }

            Parallel.ForEach(batch,
                new ParallelOptions { MaxDegreeOfParallelism = options.MaxWorkers, CancellationToken = ct },
                path =>
                {
                    var (ok, entries) = Scanner.EnumerateDirectory(PathEx.ToExtendedPath(path), ct);
                    var isReparse = reparseFlags.TryGetValue(KeyOf(path), out var ir) && ir;
                    listings[KeyOf(path)] = (ok, isReparse, entries);
                    Interlocked.Increment(ref enumerated);
                    Report(Interlocked.Read(ref enumerated), batch.Count, $"重扫 {path}");
                });

            // 新子树发现：枚举结果中不在基底、也尚未枚举的子目录
            foreach (var path in batch)
            {
                if (!listings.TryGetValue(KeyOf(path), out var listing) || !listing.Ok) continue;
                foreach (var e in listing.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((e.Attributes & FileAttributes.Directory) == 0) continue;
                    if ((e.Attributes & FileAttributes.ReparsePoint) != 0) continue; // 不穿透
                    var childKey = KeyOf(JoinDisplay(path, e.Name));
                    if (!baseByPath.ContainsKey(childKey) && !listings.ContainsKey(childKey))
                    {
                        newDirMtime[childKey] = e.ModifiedUtc; // 新目录自身 mtime 来自父清单条目
                        toScan.Enqueue(childKey);
                    }
                }
            }
        }

        // ---------- 装配：建节点 → 连边 → 可达性 → 自底向上聚合 ----------
        long inaccessibleCount = 0, reparseCount = 0, cloudRescanned = 0;
        var nodeByPath = new Dictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase);
        var reusedByPath = new Dictionary<string, (DirNode Node, long BaseDirId)>(StringComparer.OrdinalIgnoreCase);
        var reusedNodeById = new Dictionary<long, DirNode>();
        var rescanRecords = new Dictionary<DirNode, List<FileRecord>>();
        var isEnumerated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) 枚举节点（根名固定空串；mtime：根用现场 stat，基底目录用初筛当前值，新目录用父清单条目）
        var rootMtime = TryGetDirMtimeUtc(displayRoot);
        foreach (var (path, listing) in listings)
        {
            ct.ThrowIfCancellationRequested();
            var isRoot = string.Equals(path, rootKey, StringComparison.OrdinalIgnoreCase);
            DateTime? nodeMtime;
            if (isRoot)
            {
                nodeMtime = rootMtime;
            }
            else if (baseByPath.TryGetValue(KeyOf(path), out var bInfo) && screenMtime.TryGetValue(bInfo.DirId, out var sm))
            {
                // 不可访问目录现场 stat 拿不到 mtime 时回退基正值：全量扫描的该节点时间同样取自
                // 父目录清单条目，二者同源；否则与全量快照的对账会出现 mtime 假差异。
                nodeMtime = sm ?? (bInfo.IsInaccessible ? bInfo.ModifiedUtc : null);
            }
            else
            {
                nodeMtime = newDirMtime.TryGetValue(KeyOf(path), out var nm) ? nm : null;
            }

            var node = new DirNode
            {
                Name = isRoot ? "" : LeafName(path),
                Path = isRoot ? displayRoot : path,
                IsReparsePoint = listing.IsReparse,
                ModifiedUtc = nodeMtime,
            };
            nodeByPath[path] = node;
            isEnumerated.Add(path);

            if (!listing.Ok)
            {
                node.IsInaccessible = true;
                Interlocked.Increment(ref inaccessibleCount);
                continue;
            }

            var records = new List<FileRecord>();
            foreach (var e in listing.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if ((e.Attributes & FileAttributes.Directory) != 0)
                {
                    node.DirectDirCount++;
                    if ((e.Attributes & FileAttributes.ReparsePoint) != 0)
                        Interlocked.Increment(ref reparseCount);
                }
                else
                {
                    long logical = e.Length;
                    long alloc = Scanner.RoundAlloc(logical, cluster);
                    node.DirectLogicalSize += logical;
                    node.DirectAllocatedSize += alloc;
                    node.DirectFileCount++;

                    bool cloud = e.Attributes.IsCloudPlaceholder();
                    if (cloud)
                    {
                        node.HasCloudPlaceholders = true; // 直接层标记；聚合趟再向上传播
                        Interlocked.Increment(ref cloudRescanned);
                    }

                    records.Add(new FileRecord(node, e.Name, logical, alloc, e.ModifiedUtc, e.Attributes, cloud));

                    if (logical >= options.LargeFileThresholdBytes)
                    {
                        (node.LargeFiles ??= new List<FileItem>()).Add(new FileItem
                        {
                            Name = e.Name,
                            Parent = node,
                            LogicalSize = logical,
                            AllocatedSize = alloc,
                            ModifiedUtc = e.ModifiedUtc,
                            Attributes = e.Attributes,
                            IsCloudPlaceholder = cloud,
                        });
                    }
                }
            }
            rescanRecords[node] = records;
        }

        // 2) 复用节点（初筛判定 mtime 相等且存在且可访问）
        foreach (var d in baseDirs)
        {
            ct.ThrowIfCancellationRequested();
            if (!screen.TryGetValue(d.DirId, out var s) || s.Rescan) continue;
            if (nodeByPath.ContainsKey(KeyOf(d.Path))) continue; // 枚举节点优先（不应发生，防碰撞）
            var data = baseSource.GetReuseData(d.DirId);
            if (data is null) continue;

            var node = new DirNode
            {
                Name = LeafName(d.Path),
                Path = d.Path,
                IsReparsePoint = d.IsReparsePoint,
                ModifiedUtc = screenMtime.TryGetValue(d.DirId, out var cm) ? cm : d.ModifiedUtc,
                DirectLogicalSize = data.DirectLogical,
                DirectAllocatedSize = data.DirectAllocated,
                DirectFileCount = data.DirectFiles,
                DirectDirCount = data.DirectDirs,
            };
            if (data.DirectHasCloud) node.HasCloudPlaceholders = true;
            foreach (var f in data.LargeFiles)
            {
                (node.LargeFiles ??= new List<FileItem>()).Add(new FileItem
                {
                    Name = f.Name,
                    Parent = node,
                    LogicalSize = f.LogicalSize,
                    AllocatedSize = f.AllocatedSize,
                    ModifiedUtc = f.ModifiedUtc,
                    Attributes = f.Attributes,
                    IsCloudPlaceholder = f.IsCloudPlaceholder,
                });
            }
            if (d.IsReparsePoint) Interlocked.Increment(ref reparseCount);

            nodeByPath[KeyOf(d.Path)] = node;
            reusedByPath[KeyOf(d.Path)] = (node, d.DirId);
            reusedNodeById[d.DirId] = node;
        }

        // 3) 连边：枚举父用清单，复用父用基底连边
        foreach (var (path, listing) in listings)
        {
            if (!listing.Ok) continue;
            var parent = nodeByPath[path];
            foreach (var e in listing.Entries)
            {
                if ((e.Attributes & FileAttributes.Directory) == 0) continue;
                if (nodeByPath.TryGetValue(KeyOf(JoinDisplay(path, e.Name)), out var child))
                {
                    child.Parent = parent;
                    parent.Children.Add(child);
                }
            }
        }
        var baseByParentId = baseDirs
            .Where(d => d.ParentDirId is not null)
            .GroupBy(d => d.ParentDirId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (path, (node, baseDirId)) in reusedByPath)
        {
            if (!baseByParentId.TryGetValue(baseDirId, out var children)) continue;
            foreach (var c in children)
            {
                if (nodeByPath.TryGetValue(KeyOf(c.Path), out var child))
                {
                    child.Parent = node;
                    node.Children.Add(child);
                }
            }
        }

        // 2b) 改名顶层：旧父链已清空，按**新路径的父目录**显式挂一次。
        // 新父目录的 mtime 在改名时必然变化（USN 也会把它放进强制集），因此正常都会被重扫并
        // 在清单连边阶段挂上；这里显式挂接是兜底 + 去重，避免依赖枚举顺序。
        foreach (var (baseDirId, newPath) in renamedRootNewPaths)
        {
            if (!reusedNodeById.TryGetValue(baseDirId, out var node)) continue;
            var parentPath = ParentDisplayOf(newPath);
            if (parentPath is null || !nodeByPath.TryGetValue(KeyOf(parentPath), out var parent)) continue;
            if (ReferenceEquals(parent, node)) continue;
            if (!parent.Children.Contains(node))
            {
                node.Parent = parent;
                parent.Children.Add(node);
            }
        }

        // 4) 根可达性过滤：孤儿（被移走的复用目录等）不进树、不参与落库
        var root = nodeByPath.TryGetValue(KeyOf(displayRoot), out var r)
            ? r
            : throw new InvalidOperationException($"增量装配失败：根节点缺失 {displayRoot}");
        var reachable = new HashSet<DirNode>();
        var stack = new Stack<DirNode>();
        stack.Push(root);
        while (stack.TryPop(out var n))
        {
            if (!reachable.Add(n)) continue;
            foreach (var c in n.Children) stack.Push(c);
        }

        var reusedIds = new Dictionary<DirNode, long>();
        var recordsOut = new Dictionary<DirNode, List<FileRecord>>();
        foreach (var n in reachable)
        {
            if (reusedByPath.TryGetValue(KeyOf(n.Path), out var ru)) reusedIds[n] = ru.BaseDirId;
            if (rescanRecords.TryGetValue(n, out var rec)) recordsOut[n] = rec;
        }

        // 5) 自底向上重算全树聚合（复用粒度=按目录，树聚合必须重算）
        var byDepth = reachable.OrderByDescending(n => DepthOf(n.Path)).ToList();
        foreach (var n in byDepth)
        {
            ct.ThrowIfCancellationRequested();
            long logical = n.DirectLogicalSize;
            long alloc = n.DirectAllocatedSize;
            long files = n.DirectFileCount;
            long dirs = 0;
            // 云占位符：初值取节点自身的"直接层"标记（枚举期写、复用期来自基底 file_records），
            // 再对子节点做"或"——与全量扫描的聚合语义逐字一致。
            // 不能拿 LargeFiles 反推：占位符通常只有几 KB，永远进不了大文件明细，
            // 反推会把整个祖先链的 has_cloud 抹成 false（与全量逐节点等价性被破坏）。
            var cloud = n.HasCloudPlaceholders;
            foreach (var c in n.Children)
            {
                logical += c.LogicalSize;
                alloc += c.AllocatedSize;
                files += c.FileCount;
                dirs += c.DirCount + 1;
                if (c.HasCloudPlaceholders) cloud = true;
            }
            n.LogicalSize = logical;
            n.AllocatedSize = alloc;
            n.FileCount = files;
            n.DirCount = dirs;
            n.HasCloudPlaceholders = cloud;
        }

        int rescanned = 0, reused = 0;
        foreach (var n in reachable)
        {
            if (reusedIds.ContainsKey(n)) reused++;
            else if (isEnumerated.Contains(KeyOf(n.Path))) rescanned++;
        }

        return new IncrementalScanOutcome(
            root,
            reusedIds,
            recordsOut,
            enumerated,
            Interlocked.Read(ref inaccessibleCount),
            Interlocked.Read(ref reparseCount),
            Interlocked.Read(ref cloudRescanned),
            (int)Interlocked.Read(ref screened),
            rescanned,
            reused,
            stopwatch.Elapsed,
            options.MaxWorkers)
        {
            SuspectedSkewDirs = (int)Interlocked.Read(ref skewAbsorbed),
            MtimeToleranceSeconds = tolerance,
            UsnForcedDirs = (int)Interlocked.Read(ref forcedHits),
            UsnRenamedDirs = renamedRootNewPaths.Count,
        };
    }

    /// <summary>
    /// 把基底目录路径按 rename 映射重写（改名不改变子树内容，因此整棵子树可以直接复用）。
    /// 校验保守：映射后与别的目录路径撞车、或改名顶层的新父目录不在基底/不是根，就整批放弃优化
    /// （退回常规重扫），绝不带着可能错挂的树继续。
    /// </summary>
    internal static List<DirReuseInfo> ApplyDirectoryRenames(
        IReadOnlyList<DirReuseInfo> dirs, IDirectoryRenameMap renames,
        string displayRoot, Dictionary<long, string> renamedRoots)
    {
        var rootKey = KeyOf(displayRoot);
        var proposed = new List<(DirReuseInfo Dir, string? NewPath)>(dirs.Count);
        foreach (var d in dirs)
        {
            string? newPath = null;
            if (!string.Equals(KeyOf(d.Path), rootKey, StringComparison.OrdinalIgnoreCase))
            {
                newPath = renames.Remap(d.Path);
                if (newPath is not null)
                {
                    newPath = KeyOf(newPath);
                    if (!PathEx.IsUnderOrEqual(newPath, displayRoot)) newPath = null;
                }
            }
            proposed.Add((d, newPath));
        }

        // 撞车/大小写等价：映射后重复的路径无法同时落库，放弃整批优化
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (d, np) in proposed)
            if (!keys.Add(KeyOf(np ?? d.Path))) return dirs.ToList();

        var finalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (d, np) in proposed) finalKeys.Add(KeyOf(np ?? d.Path));

        // 改名顶层必须能把新父目录在最终基底里找到；否则显式挂接会落空、整棵子树变孤儿
        foreach (var (d, np) in proposed)
        {
            if (np is null || !renames.IsRenameRoot(d.Path)) continue;
            var parent = ParentDisplayOf(np);
            if (parent is null || !finalKeys.Contains(KeyOf(parent)))
                return dirs.ToList();
        }

        var result = new List<DirReuseInfo>(dirs.Count);
        foreach (var (d, np) in proposed)
        {
            if (np is null)
            {
                result.Add(d);
                continue;
            }
            var isRoot = renames.IsRenameRoot(d.Path);
            result.Add(d with { Path = np, ParentDirId = isRoot ? null : d.ParentDirId });
            if (isRoot) renamedRoots[d.DirId] = np;
        }
        return result;
    }

    /// <summary>
    /// 本次差异是否只是跨源偏差：有差异但没超过容差（因而被判复用）。
    /// 这类目录越多，说明容差正在抵消"基底取自父清单、现场直读"的读数差；
    /// 若长期偏高，应考虑调大容差而不是怀疑扫描器漏扫。
    /// </summary>
    internal static bool IsAbsorbedSkew(DateTime? baseMtime, DateTime? currentMtime,
        double toleranceSeconds, bool rescanned)
    {
        if (rescanned || baseMtime is not { } b || currentMtime is not { } c)
            return false;
        var delta = Math.Abs((b - c).TotalSeconds);
        return delta > 0 && delta <= toleranceSeconds;
    }

    /// <summary>目录 mtime（UTC）；缺失/不可访问/1601 哨兵返回 null。</summary>
    private static DateTime? TryGetDirMtimeUtc(string displayPath)
    {
        try
        {
            var mt = Directory.GetLastWriteTimeUtc(PathEx.ToExtendedPath(displayPath));
            return mt == default ? null : mt;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 初筛判定（纯函数，决策表用例见 IncrementalScreenTests）：
    ///  - 基值为不可访问 → 恒重扫（枚举一次才能重新判定"现在能不能读"，ACL 变化不改 mtime）；
    ///  - 可访问但本次 stat 失败 → 视为已消失，由父目录重枚举兜底；
    ///  - 可访问且 mtime 在容差内 → 复用。
    /// </summary>
    internal static (bool Rescan, bool Exists, bool Inaccessible) ScreenBaseDir(
        bool baseInaccessible, DateTime? baseMtime, DateTime? currentMtime, double toleranceSeconds)
    {
        if (baseInaccessible)
            return (true, currentMtime is not null, true);

        if (currentMtime is not { } current)
            return (true, false, false);

        // 容差滤掉"父目录枚举清单"与"直接 stat"两个读数来源的差异（实测 10.2~10.5ms，默认 50ms）
        var rescan = baseMtime is not { } baseMt
            || Math.Abs((baseMt - current).TotalSeconds) > toleranceSeconds;
        return (rescan, true, false);
    }

    /// <summary>入队条件：需要重扫且"仍存在或基值为不可访问"；真被删掉的目录不重扫（父目录重枚举即可发现）。</summary>
    internal static bool ShouldEnumerate((bool Rescan, bool Exists, bool Inaccessible) screen)
        => screen.Rescan && (screen.Exists || screen.Inaccessible);

    /// <summary>已经验证为绝对路径的目录索引键。键不能用于访问磁盘或保存扫描根。</summary>
    private static string KeyOf(string path) => path.TrimEnd('\\');

    private static string JoinDisplay(string parent, string name)
        => parent.EndsWith('\\') ? parent + name : parent + "\\" + name;

    /// <summary>展示路径的父目录；卷根返回 null。</summary>
    private static string? ParentDisplayOf(string path)
    {
        var key = KeyOf(path);
        var idx = key.LastIndexOf('\\');
        if (idx < 0) return null;
        return idx == 2 && key[1] == ':' ? key[..2] + "\\" : key[..idx];
    }

    private static string LeafName(string path)
    {
        var key = KeyOf(path);
        if (key.Length == 2 && key[1] == ':') return "";                 // 卷根 "C:"
        if (key.StartsWith("\\\\"))
        {
            var parts = key.Split('\\');
            if (parts.Length <= 3) return "";                            // UNC 根 \\server\share
        }
        var idx = key.LastIndexOf('\\');
        return idx < 0 ? key : key[(idx + 1)..];
    }

    private static int DepthOf(string path) => KeyOf(path).Split('\\').Length;
}
