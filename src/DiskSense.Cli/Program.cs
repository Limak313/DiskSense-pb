using System.Text;
using System.Text.Json;
using DiskSense.Core.Classification;
using DiskSense.Core.Cleanup;
using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Rules;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using DiskSense.Core.Updates;
using DiskSense.Core.Utils;

namespace DiskSense.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            if (args is [RecycleBinOperation.WorkerArgument])
                return RecycleBinOperation.RunWorkerAsync().GetAwaiter().GetResult();
            if (args.Length == 0)
                return PrintHelp();

            return args[0].ToLowerInvariant() switch
            {
                "volumes" => CmdVolumes(),
                "scan" => CmdScan(args[1..]),
                "analyze" => CmdAnalyze(args[1..]),
                "suggest" => CmdSuggest(args[1..]),
                "clean" => CmdClean(args[1..]),
                "snapshots" => CmdSnapshots(args[1..]),
                "--version" => PrintVersion(),
                "help" or "--help" or "-h" => PrintHelp(),
                _ => Fail($"未知命令: {args[0]}（运行 disksense help 查看用法）"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"错误: {ex.Message}");
            return 2;
        }
    }

    private static int PrintVersion()
    {
        Console.WriteLine(BuildVersion.LocalBuildId is { } id
            ? $"{BuildVersion.ReleaseVersion}+local.{id}"
            : BuildVersion.ReleaseVersion);
        return 0;
    }

    // ---------- volumes ----------

    private static int CmdVolumes()
    {
        var volumes = VolumeService.GetVolumes();
        Console.WriteLine($"{"盘符",-6}{"卷标",-14}{"类型",-10}{"总容量",12}{"已用",12}{"可用",12}  {"使用率",6}");
        foreach (var v in volumes)
        {
            Console.WriteLine(
                $"{v.Name,-6}{v.Label,-14}{v.Type,-10}" +
                $"{SizeFormat.Human(v.TotalBytes),12}{SizeFormat.Human(v.UsedBytes),12}{SizeFormat.Human(v.FreeBytes),12}  {SizeFormat.Percent(v.UsedBytes, v.TotalBytes),6}");
        }
        return 0;
    }

    // ---------- scan ----------

    private static int CmdScan(string[] args)
    {
        string? target = null;
        int top = 100, workers = 0, depth = 1;
        double thresholdMb = 64;
        bool json = false, save = false, ledger = false, incremental = false, verbose = false, quiet = false;
        double toleranceMs = ScanTuning.DefaultMtimeToleranceSeconds * 1000;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--top" when i + 1 < args.Length: top = ParseIntOption("--top", args[++i]); break;
                case "--workers" when i + 1 < args.Length: workers = ParseIntOption("--workers", args[++i]); break;
                case "--threshold" when i + 1 < args.Length: thresholdMb = ParseDoubleOption("--threshold", args[++i]); break;
                case "--depth" when i + 1 < args.Length: depth = ParseIntOption("--depth", args[++i]); break;
                case "--tolerance-ms" when i + 1 < args.Length: toleranceMs = ParseDoubleOption("--tolerance-ms", args[++i]); break;
                case "--json": json = true; break;
                case "--verbose": verbose = true; break;
                case "--quiet": quiet = true; break;
                case "--save": save = true; break;
                case "--ledger": ledger = true; save = true; break;
                case "--incremental": incremental = true; save = true; ledger = true; break;
                default:
                    if (target is null) target = args[i];
                    else return Fail($"多余参数: {args[i]}");
                    break;
            }
        }

        if (string.IsNullOrEmpty(target))
            return Fail("用法: disksense scan <路径> [--top N] [--depth D] [--workers N] [--threshold MB] [--tolerance-ms N] [--verbose] [--json] [--quiet]");
        target = ScanRoot.Normalize(target);

        var options = new ScanOptions
        {
            LargeFileThresholdBytes = (long)(thresholdMb * 1024 * 1024),
            TopFileCount = top,
            MtimeToleranceSeconds = ScanTuning.ClampMtimeTolerance(toleranceMs / 1000),
        };
        if (workers > 0) options.MaxWorkers = Math.Clamp(workers, 1, 64);

        List<FileRecord>? ledgerRecords = null;
        if (ledger || incremental)
        {
            ledgerRecords = new List<FileRecord>();
            options.FileSink = new FileRecordBuffer(ledgerRecords); // 增量隐含流水（基底资格闸要求）
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        // 增量路径：以最近合格快照为基底（隐含 --save）；无合格基底自动回退全量
        if (incremental)
        {
            var store = new SnapshotStore();
            SnapshotStore.SnapshotIncrementalAttempt attempt;
            try
            {
                attempt = store.TryIncrementalRescanDetailed(target, options, cts.Token, progress: (json || quiet) ? null : new Progress<ScanProgress>(p =>
                    Console.Write($"\r  {Truncate(p.CurrentPath, 90)}   ")));
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("已取消。");
                return 1;
            }

            if (attempt.Result is not null)
            {
                var incr = attempt.Result;
                if (!quiet)
                {
                    Console.WriteLine($"  {incr.Provenance}");
                    if (incr.Diagnostics?.UsnMode == "compat")
                        Console.WriteLine($"  ⚠ {SnapshotLoad.CompatWarning}。可执行全量扫描复核。");
                    if (verbose)
                        PrintIncrementalDiagnostics(incr.Diagnostics);
                    if (!json) PrintResult(incr.Result, depth);
                    else PrintJson(incr.Result, depth);
                    Console.WriteLine($"  快照 #{incr.Info.SnapshotId} 已保存（kind=incremental，本次写入流水差异 {incr.Info.FileRecordRows} 行，链深 {incr.Info.DeltaDepth}）");
                }
                return 0;
            }
            if (!quiet)
            {
                Console.WriteLine($"  无合格增量基底（{SnapshotStore.DescribeFallback(attempt.FallbackReason)}），回退全量扫描…");
                if (verbose)
                {
                    Console.WriteLine($"  回退原因: {attempt.FallbackReason}（{SnapshotStore.DescribeFallback(attempt.FallbackReason)}）");
                    Console.WriteLine($"  容差: {options.MtimeToleranceSeconds * 1000:F0}ms（该参数只影响增量初筛，本次全量不受影响）");
                }
            }
        }

        var scanner = new Scanner();
        ScanResult result;
        // 检查点取在扫描开始前：扫描期间发生的变更下次会被重新读一遍（多扫不丢扫）
        var usnCheckpoint = save ? SnapshotStore.TryGetUsnCheckpoint(target) : null;
        if (!quiet && !json)
        {
            var progress = new Progress<ScanProgress>(p =>
            {
                Console.Write($"\r  扫描中: {SizeFormat.Count(p.DirsScanned)} 目录 / {SizeFormat.Count(p.FilesSeen)} 文件 / {SizeFormat.Human(p.LogicalBytesSeen)}  {Truncate(p.CurrentPath, 48)}   ");
            });
            result = scanner.Scan(target, options, cts.Token, progress);
            Console.Write("\r" + new string(' ', 120) + "\r");
            PrintResult(result, depth);
        }
        else if (!quiet)
        {
            result = scanner.Scan(target, options, cts.Token);
            PrintJson(result, depth);
        }
        else
        {
            // --quiet 不打印进度与结果，调度任务只关心退出码
            result = scanner.Scan(target, options, cts.Token);
        }

        if (result.WasCancelled || cts.IsCancellationRequested) return 1;

        if (save && !SnapshotStore.IsVolumeRoot(target))
        {
            // 子目录扫描落库会被当成整卷快照、还参与每卷保留策略，会把整卷快照挤掉
            if (!quiet) Console.WriteLine("  跳过保存：--save 只对卷根生效（当前目标是子目录）");
            return 0;
        }

        if (save)
        {
            try
            {
                var info = new SnapshotStore().Save(result, options, ledger ? ledgerRecords : null,
                    SnapshotSavePolicy.Auto, usnCheckpoint, cts.Token);
                if (!quiet)
                {
                    if (info.Deduped)
                    {
                        Console.WriteLine($"  跳过重复保存：10 分钟内已有同内容快照 #{info.SnapshotId}（占用差 <0.1%）");
                    }
                    else
                    {
                        Console.WriteLine($"  快照 #{info.SnapshotId} 已保存（{info.DirRows} 目录 / {info.TopFileRows} 大文件明细"
                            + (ledger || incremental ? $" / 本次流水差异 {info.FileRecordRows} 行（链深 {info.DeltaDepth}）" : "")
                            + $"；剩余保留策略每卷 {SnapshotStore.DefaultKeep} 份）");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (!quiet) Console.WriteLine("已取消。");
                return 1;
            }
            catch (Exception ex)
            {
                // 快照是可牺牲的缓存；但 --save 明确要求落库，失败要让调度任务拿到非零退出码
                Console.Error.WriteLine($"  ⚠ 快照保存失败: {ex.Message}");
                return 2;
            }
        }
        return 0;
    }

    // ---------- snapshots ----------

    private static int CmdSnapshots(string[] args)
    {
        if (args.Length == 0)
            return Fail("用法: disksense snapshots (list [盘符] | show <id> | delete <id> [--yes] | prune [盘符] [--keep N] [--yes])");

        var store = new SnapshotStore();
        switch (args[0].ToLowerInvariant())
        {
            case "list":
            {
                string? volume = args.Length > 1 ? args[1] : null;
                var list = store.List(volume);
                if (list.Count == 0)
                {
                    Console.WriteLine("（无快照。用 disksense scan <路径> --save 生成）");
                    return 0;
                }
                Console.WriteLine("  ID    创建(本地)          类型    差异链  根路径                                       估算占用    文件      目录    版本");
                foreach (var s in list)
                {
                    var chain = s.DeltaDepth == 0 ? "—" : $"#{s.DeltaDepth}";
                    var kind = s.Scope is null ? "范围未核验" : s.Kind == "incremental" ? "增量" : "全量";
                    Console.WriteLine(
                        $"  #{s.SnapshotId,-4}{s.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} {kind,-5}{chain,6}  {Truncate(s.RootPath, 34),-36}{SizeFormat.Human(s.TotalAllocated),10}  {SizeFormat.Count(s.FileCount),8}  {SizeFormat.Count(s.DirCount),6}  {s.ScannerVersion}");
                }
                return 0;
            }
            case "show":
            {
                if (args.Length < 2 || !long.TryParse(args[1], out var id))
                    return Fail("用法: disksense snapshots show <id>");
                var summary = store.List().FirstOrDefault(s => s.SnapshotId == id);
                if (summary is null) return Fail($"快照不存在: #{id}");

                var load = store.Load(id, summary.RootPath);
                Console.WriteLine($"快照 #{id}   创建于 {summary.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}   根 {summary.RootPath}");
                Console.WriteLine($"  类型: {summary.Kind}    链深: {summary.ChainDepth}    基底: {(summary.BaseSnapshotId is { } b ? "#" + b : "—")}");
                Console.WriteLine($"  文件差异链: 深 {summary.DeltaDepth}    差异父: {(summary.ParentSnapshotId is { } p ? "#" + p : "—")}");
                Console.WriteLine($"  有效性: {load.Validity switch { SnapshotValidity.Valid => "有效", SnapshotValidity.Stale => "可能过时", _ => "不可用" }}");
                foreach (var reason in load.InvalidReasons) Console.WriteLine($"    ✗ {reason}");
                foreach (var reason in load.StaleReasons) Console.WriteLine($"    ⚠ {reason}");
                if (load.CoverageWarning is { } warning) Console.WriteLine($"    ⚠ {warning}");
                if (load.Result is { } r)
                {
                    Console.WriteLine($"  逻辑大小: {SizeFormat.Human(r.TotalLogical)}    估算占用: {SizeFormat.Human(r.TotalAllocated)}");
                    Console.WriteLine($"  文件: {SizeFormat.Count(r.TotalFiles)}    目录: {SizeFormat.Count(r.TotalDirs)}    链接: {SizeFormat.Count(r.ReparseCount)}    云占位符: {SizeFormat.Count(r.CloudFileCount)}");
                    Console.WriteLine($"  扫描耗时: {r.Elapsed.TotalSeconds:F1}s ({r.Workers} 线程)    扫描器版本: {summary.ScannerVersion}");
                    if (r.TopFiles.Count > 0)
                    {
                        Console.WriteLine($"  Top 文件（前 {Math.Min(10, r.TopFiles.Count)}）:");
                        foreach (var f in r.TopFiles.Take(10))
                            Console.WriteLine($"    {SizeFormat.Human(f.LogicalSize),10}  {f.FullPath}");
                    }
                }
                return 0;
            }
            case "delete":
            {
                if (args.Length < 2 || !long.TryParse(args[1], out var id))
                    return Fail("用法: disksense snapshots delete <id> [--yes]");
                bool yes = args.Any(a => a is "--yes" or "-y");
                var summary = store.List().FirstOrDefault(s => s.SnapshotId == id);
                if (summary is null) return Fail($"快照不存在: #{id}");

                Console.WriteLine($"将删除快照 #{id}（{summary.RootPath}  {summary.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {SizeFormat.Human(summary.TotalAllocated)}）。");
                if (!yes)
                {
                    Console.Write("确认执行？输入 yes 继续: ");
                    if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("已取消。");
                        return 0;
                    }
                }

                Console.WriteLine(store.Delete(id) ? $"已删除快照 #{id}" : $"快照 #{id} 已不存在");
                return 0;
            }
            case "prune":
            {
                int keep = SnapshotStore.DefaultKeep;
                bool yes = false;
                string? volume = null;
                for (int i = 1; i < args.Length; i++)
                {
                    switch (args[i].ToLowerInvariant())
                    {
                        case "--keep" when i + 1 < args.Length: keep = ParseIntOption("--keep", args[++i]); break;
                        case "--yes" or "-y": yes = true; break;
                        default:
                            if (!args[i].StartsWith('-') && volume is null) volume = args[i];
                            else return Fail("用法: disksense snapshots prune [盘符] [--keep N] [--yes]");
                            break;
                    }
                }

                Console.WriteLine($"将按每卷保留最近 {keep} 份快照清理" + (volume is null ? "（全部卷）" : $"（卷 {volume}）") + "。");
                if (!yes)
                {
                    Console.Write("确认执行？输入 yes 继续: ");
                    if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("已取消。");
                        return 0;
                    }
                }

                if (volume is not null)
                {
                    var pruned = store.Prune(volume, keep);
                    Console.WriteLine(pruned.Count > 0
                        ? $"已删除 {pruned.Count} 份: {string.Join(", ", pruned.Select(i => "#" + i))}"
                        : "没有需要删除的快照。");
                }
                else
                {
                    var total = 0;
                    foreach (var (volRoot, pruned) in store.PruneAll(keep))
                    {
                        total += pruned.Count;
                        Console.WriteLine($"  {volRoot}: 删除 {pruned.Count} 份");
                    }
                    Console.WriteLine(total == 0 ? "没有需要删除的快照。" : $"共删除 {total} 份。");
                }
                return 0;
            }
            default:
                return Fail($"未知子命令: {args[0]}（可用: list / show / delete / prune）");
        }
    }

    /// <summary>增量三段诊断（--verbose）：初筛规模 / 重扫与复用 / 被容差吸收的疑似跨源偏差。</summary>
    private static void PrintIncrementalDiagnostics(SnapshotStore.IncrementalDiagnostics? d)
    {
        if (d is null)
        {
            Console.WriteLine("  诊断: 本次没有产出增量统计（未走到增量路径）");
            return;
        }
        Console.WriteLine($"  初筛: {SizeFormat.Count(d.InitialFilterDirs)} 个基底目录（容差 {d.MtimeToleranceSeconds * 1000:F0}ms）");
        Console.WriteLine($"  重扫: {SizeFormat.Count(d.RescannedDirs)} 个目录；复用: {SizeFormat.Count(d.ReusedDirs)} 个");
        Console.WriteLine($"  疑似跨源偏差: {SizeFormat.Count(d.SuspectedSkewDirs)} 个（mtime 有差异但被容差吸收，按复用处理）");
        Console.WriteLine(d.UsnMode == "exact"
            ? $"  USN: 精确模式，读 {SizeFormat.Count(d.UsnRecordsRead)} 条日志 → {SizeFormat.Count(d.UsnChangedDirs)} 个变更目录（额外强制重扫 {d.UsnForcedDirs} 个，改名复用 {d.UsnRenamedDirs} 棵子树）"
            : $"  USN: 不可用，走 mtime 兼容模式（{d.UsnMode}）");
    }

    private static void PrintResult(ScanResult r, int depth)
    {
        Console.WriteLine("──────────────────────────────────────────────────────────");
        Console.WriteLine($"路径:       {r.RootPath}{(r.WasCancelled ? "   [已取消，以下为部分结果]" : "")}");
        Console.WriteLine($"逻辑大小:   {SizeFormat.Human(r.TotalLogical)}    估算占用: {SizeFormat.Human(r.TotalAllocated)}");
        Console.WriteLine($"文件:       {SizeFormat.Count(r.TotalFiles)}    目录: {SizeFormat.Count(r.TotalDirs)}");
        Console.WriteLine($"耗时:       {r.Elapsed.TotalSeconds:F1}s ({r.Workers} 线程)    簇大小: {r.ClusterSize:N0} B");
        Console.WriteLine($"不可访问:   {SizeFormat.Count(r.InaccessibleCount)} 目录    链接: {SizeFormat.Count(r.ReparseCount)}    云占位符: {SizeFormat.Count(r.CloudFileCount)} 文件");
        Console.WriteLine("──────────────────────────────────────────────────────────");
        Console.WriteLine($"一级子目录（按估算占用，前 {depth * 40} 项）:");
        Console.WriteLine();
        PrintTree(r.Root, r.TotalAllocated, depth, 0, limitPerLevel: 40);
        Console.WriteLine();

        Console.WriteLine($"Top 大文件（≥ {SizeFormat.Human(r.TopFiles.Count > 0 ? r.TopFiles[0].LogicalSize : 0)}，共 {r.TopFiles.Count} 项）:");
        for (int i = 0; i < r.TopFiles.Count; i++)
        {
            var f = r.TopFiles[i];
            var cloud = f.IsCloudPlaceholder ? " [云占位符]" : "";
            Console.WriteLine($"  {i + 1,3}. {SizeFormat.Human(f.LogicalSize),10}  {f.FullPath}{cloud}");
        }
    }

    private static void PrintTree(DirNode node, long total, int maxDepth, int level, int limitPerLevel)
    {
        if (level >= maxDepth)
            return;
        int shown = 0;
        foreach (var c in node.Children.OrderByDescending(x => x.AllocatedSize))
        {
            if (shown++ >= limitPerLevel) break;
            if (c.AllocatedSize == 0 && c.IsReparsePoint) continue;

            var barLen = total > 0 ? (int)Math.Round(30.0 * c.AllocatedSize / total) : 0;
            barLen = Math.Clamp(barLen, 0, 30);
            var flag = c.IsInaccessible ? "  [部分不可访问]" : "";
            var reparse = c.IsReparsePoint ? "  [链接,未穿透]" : "";
            var cloud = c.HasCloudPlaceholders ? "  [含云占位符]" : "";
            Console.WriteLine(
                $"  {new string(' ', level * 2)}{c.Name,-40}{SizeFormat.Human(c.AllocatedSize),10}  {SizeFormat.Percent(c.AllocatedSize, total),6}  {new string('█', barLen)}{reparse}{flag}{cloud}");
            PrintTree(c, total, maxDepth, level + 1, limitPerLevel);
        }
    }

    private static void PrintJson(ScanResult r, int depth)
    {
        var dto = new
        {
            root = r.RootPath,
            cancelled = r.WasCancelled,
            elapsedSeconds = Math.Round(r.Elapsed.TotalSeconds, 2),
            workers = r.Workers,
            clusterSize = r.ClusterSize,
            logicalBytes = r.TotalLogical,
            allocatedBytes = r.TotalAllocated,
            files = r.TotalFiles,
            dirs = r.TotalDirs,
            inaccessibleDirs = r.InaccessibleCount,
            reparseCount = r.ReparseCount,
            cloudFiles = r.CloudFileCount,
            children = CollectChildren(r.Root, depth).Select(n => new
            {
                path = n.Path,
                logicalBytes = n.LogicalSize,
                allocatedBytes = n.AllocatedSize,
                files = n.FileCount,
                dirs = n.DirCount,
                isReparsePoint = n.IsReparsePoint,
                inaccessible = n.IsInaccessible,
                hasCloudPlaceholders = n.HasCloudPlaceholders,
            }),
            topFiles = r.TopFiles.Select(f => new
            {
                path = f.FullPath,
                logicalBytes = f.LogicalSize,
                allocatedBytes = f.AllocatedSize,
                modifiedUtc = f.ModifiedUtc,
                isCloudPlaceholder = f.IsCloudPlaceholder,
            }),
            extensions = r.ExtensionStats?.Take(30).Select(kv => new
            {
                ext = kv.Key,
                files = kv.Value.Files,
                logicalBytes = kv.Value.LogicalSize,
            }),
        };
        Console.WriteLine(JsonSerializer.Serialize(dto, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
    }

    private static IEnumerable<DirNode> CollectChildren(DirNode node, int depth)
    {
        foreach (var c in node.Children.OrderByDescending(x => x.AllocatedSize).Take(40))
        {
            yield return c;
            if (depth > 1)
                foreach (var g in CollectChildren(c, depth - 1))
                    yield return g;
        }
    }

    // ---------- analyze ----------

    private static int CmdAnalyze(string[] args)
    {
        string? target = null, fromSnapshot = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--from-snapshot" && i + 1 < args.Length) fromSnapshot = args[++i];
            else if (target is null && !args[i].StartsWith('-')) target = args[i];
            else return Fail("用法: disksense analyze <盘符或路径> [--from-snapshot latest|<id>]");
        }
        if (string.IsNullOrEmpty(target)) target = "C:\\";

        ScanResult scan;
        if (fromSnapshot is null)
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var progress = new Progress<ScanProgress>(p =>
                Console.Write($"\r  扫描中: {SizeFormat.Count(p.DirsScanned)} 目录 / {SizeFormat.Count(p.FilesSeen)} 文件 / {SizeFormat.Human(p.LogicalBytesSeen)}   "));
            scan = new Scanner().Scan(target, new ScanOptions(), cts.Token, progress);
            Console.Write("\r" + new string(' ', 110) + "\r");
        }
        else
        {
            var store = new SnapshotStore();
            long snapshotId;
            if (fromSnapshot.Equals("latest", StringComparison.OrdinalIgnoreCase))
            {
                var latest = store.GetLatestSnapshotId(target);
                if (latest is null)
                    return Fail($"没有可用的快照（先执行 disksense scan {target} --save）");
                snapshotId = latest.Value;
            }
            else if (!long.TryParse(fromSnapshot, out snapshotId))
                return Fail($"--from-snapshot 的值无效: \"{fromSnapshot}\"（latest 或快照 id）");

            var load = store.Load(snapshotId, target);
            if (load.Result is null)
                return Fail($"无法使用快照 #{snapshotId}: {string.Join("; ", load.InvalidReasons)}（可去掉 --from-snapshot 现场扫描）");
            foreach (var reason in load.StaleReasons)
                Console.WriteLine($"  ⚠ 快照可能过时: {reason}");
            if (load.CoverageWarning is { } warning) Console.WriteLine($"  ⚠ {warning}");
            Console.WriteLine($"（使用快照 #{snapshotId}，创建于磁盘而非现场扫描）");
            scan = load.Result;
        }

        var known = KnownPaths.Resolve();
        var report = ClassificationReport.Build(scan, known);

        long totalAlloc = Math.Max(scan.TotalAllocated, 1);
        Console.WriteLine("──────────────────────────────────────────────────────────");
        Console.WriteLine($"磁盘占用分析: {scan.RootPath}   估算占用 {SizeFormat.Human(scan.TotalAllocated)}");
        Console.WriteLine("──────────────────────────────────────────────────────────");
        Console.WriteLine("按类别归因:");
        foreach (var cat in new[] { FileCategory.System, FileCategory.AppData, FileCategory.Personal, FileCategory.DevCache, FileCategory.Other })
        {
            if (!report.Categories.TryGetValue(cat, out var s) || s.AllocatedSize == 0) continue;
            var bar = new string('█', Math.Clamp((int)(30.0 * s.AllocatedSize / totalAlloc), 0, 30));
            Console.WriteLine($"  {FileCategoryText.Of(cat),-8}{SizeFormat.Human(s.AllocatedSize),10}  {SizeFormat.Percent(s.AllocatedSize, totalAlloc),6}  {bar}");
        }

        Console.WriteLine();
        Console.WriteLine($"个人目录 Top {report.PersonalTopDirs.Count}:");
        foreach (var (label, bytes) in report.PersonalTopDirs.Take(15))
            Console.WriteLine($"  {SizeFormat.Human(bytes),10}  {label}");

        if (report.PersonalTopFiles.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"个人大文件 Top {Math.Min(10, report.PersonalTopFiles.Count)}:");
            foreach (var (path, bytes) in report.PersonalTopFiles.Take(10))
                Console.WriteLine($"  {SizeFormat.Human(bytes),10}  {path}");
        }

        var apps = report.Apps.Where(a => a.Bytes > 0).Take(15).ToList();
        if (apps.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"应用体积归因 Top {apps.Count}:");
            foreach (var a in apps)
            {
                var est = a.Estimated ? " (注册表估值)" : "";
                var ver = string.IsNullOrEmpty(a.Version) ? "" : $" ({a.Version})";
                Console.WriteLine($"  {SizeFormat.Human(a.Bytes),10}  {a.Name}{ver}{est}");
            }
        }
        return 0;
    }

    // ---------- suggest ----------

    private static int CmdSuggest(string[] args)
    {
        string rulesDir = Path.Combine(AppContext.BaseDirectory, "rules");
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--rules" && i + 1 < args.Length) rulesDir = args[++i];
            else if (!args[i].StartsWith('-')) return Fail($"多余参数: {args[i]}");
        }

        var rules = RuleEngine.LoadFromDirectory(rulesDir);
        if (rules.Count == 0)
            return Fail($"未找到规则: {rulesDir}");

        Console.WriteLine("正在干跑评估规则（不删除任何文件）…");
        var evals = RuleEngine.EvaluateAll(rules);

        foreach (var risk in new[] { RiskLevel.Safe, RiskLevel.Cautious, RiskLevel.Advanced })
        {
            var group = evals.Where(e => e.Rule.Risk == risk).ToList();
            if (group.Count == 0) continue;
            Console.WriteLine();
            Console.WriteLine($"== {(risk switch { RiskLevel.Safe => "安全级（仅回收站规则进入默认批量）", RiskLevel.Cautious => "谨慎级（需逐条勾选）", _ => "高危级（默认隐藏）" })} ==");
            foreach (var ev in group.OrderByDescending(e => e.TotalBytes))
            {
                var warn = string.Join("; ", ev.Warnings);
                var skip = string.Join("; ", ev.SkippedReasons);
                var size = ev.EstimatedSizeText;
                var files = ev.FileCount > 0 ? $" / {SizeFormat.Count(ev.FileCount)} 文件" : "";
                var action = ev.Rule.Kind switch
                {
                    RuleAction.Recycle => "回收站",
                    RuleAction.Permanent => "永久删除",
                    RuleAction.EmptyRecycleBin => "清空回收站",
                    RuleAction.Command => "官方命令",
                    _ => "?",
                };
                Console.WriteLine($"  [{ev.Rule.Id}] {ev.Rule.Title}");
                Console.WriteLine($"        预计处理: {size}{files}   方式: {action}{(ev.Rule.RequiresAdmin ? "   [需管理员]" : "")}");
                if (warn.Length > 0) Console.WriteLine($"        ⚠ {warn}");
                if (skip.Length > 0) Console.WriteLine($"        (已跳过: {skip})");
                Console.WriteLine($"        {ev.Rule.Description}");
            }
        }
        return 0;
    }

    // ---------- clean ----------

    private static int CmdClean(string[] args)
    {
        string? ruleId = null;
        bool allSafe = false, yes = false, dryRun = false, forcePermanent = false;
        string rulesDir = Path.Combine(AppContext.BaseDirectory, "rules");

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--rule" when i + 1 < args.Length: ruleId = args[++i]; break;
                case "--all-safe": allSafe = true; break;
                case "--yes" or "-y": yes = true; break;
                case "--dry-run": dryRun = true; break;
                case "--permanent": forcePermanent = true; break;
                case "--rules" when i + 1 < args.Length: rulesDir = args[++i]; break;
                default: return Fail($"用法: disksense clean (--rule <id> | --all-safe) [--dry-run] [--yes] [--permanent] [--rules 目录]");
            }
        }
        if ((ruleId is not null) == allSafe)
            return Fail("请在 --rule <id> 与 --all-safe 中选择一种。");
        if (allSafe && forcePermanent)
            return Fail("--permanent 需要用 --rule 显式选择一条规则。");

        var rules = RuleEngine.LoadFromDirectory(rulesDir);
        if (rules.Count == 0) return Fail($"未找到规则: {rulesDir}");

        var selected = ruleId is not null
            ? rules.Where(r => r.Id.Equals(ruleId, StringComparison.OrdinalIgnoreCase)).ToList()
            : rules.Where(r => r.CanIncludeInSafeBatch).ToList();
        if (selected.Count == 0)
            return Fail(ruleId is null ? "没有可批量移入回收站的安全级规则。" : $"规则不存在: {ruleId}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        IReadOnlyDictionary<string, long>? freeBefore = null;
        foreach (var rule in selected)
        {
            if (rule.Risk == RiskLevel.Advanced)
            {
                Console.WriteLine($"[{rule.Id}] 高危规则未解锁，跳过（高级风险项需在设置中显式解锁）。");
                continue;
            }

            Console.WriteLine();
            Console.WriteLine($"—— {rule.Title} [{rule.Id}] ——");
            Console.WriteLine($"  {rule.Description}");
            Console.WriteLine($"  恢复说明: {rule.Recover}");

            // 1. 干跑（磁盘内容异常不得中断整批规则）
            RuleEvaluation eval;
            try
            {
                eval = RuleEngine.Evaluate(rule, NativeMethods.IsElevated());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  ⚠ 干跑评估失败，跳过该规则: {ex.Message}");
                continue;
            }
            if (eval.Warnings.Count > 0)
                foreach (var w in eval.Warnings) Console.WriteLine($"  ⚠ {w}");
            if (eval.SkippedReasons.Count > 0)
            {
                Console.WriteLine($"  已跳过: {string.Join("; ", eval.SkippedReasons)}");
                continue;
            }

            var kindText = rule.Kind switch
            {
                RuleAction.Recycle => forcePermanent ? "永久删除（--permanent 覆盖）" : "移入回收站",
                RuleAction.Permanent => "永久删除",
                RuleAction.EmptyRecycleBin => "清空回收站",
                RuleAction.Command => $"执行官方命令: {rule.Command}",
                _ => "?",
            };
            if (rule.Kind is RuleAction.Recycle or RuleAction.Permanent)
            {
                var files = eval.EstimateRequiresElevation ? "已统计文件" : "文件";
                Console.WriteLine($"  干跑统计: {eval.EstimatedSizeText} / {SizeFormat.Count(eval.FileCount)} {files}（{kindText}）");
            }
            else
                Console.WriteLine($"  执行方式: {kindText}");

            if (dryRun)
            {
                Console.WriteLine("  (--dry-run 未执行)");
                continue;
            }

            // 清空回收站始终单独确认，包括指定 --yes 时。
            if (!yes || rule.Kind == RuleAction.EmptyRecycleBin)
            {
                var prompt = rule.Kind == RuleAction.EmptyRecycleBin
                    ? "  将永久清空各卷回收站，包括已有的待恢复文件。输入 yes 继续: "
                    : "  确认执行？输入 yes 继续: ";
                Console.Write(prompt);
                if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("  已取消。");
                    continue;
                }
            }

            // 3. 执行（CleanupService 自动处理提权与官方命令）
            CleanupReport report;
            try
            {
                freeBefore ??= VolumeFreeSpace.Capture();
                report = CleanupService.ExecuteRule(rule, forcePermanent, cts.Token,
                    msg => Console.Write($"\r  {Truncate(msg, 90)}   "));
                if (report.Mode is "recycle" or "permanent")
                    Console.Write("\r" + new string(' ', 110) + "\r");
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("\n  已取消。");
                if (freeBefore is not null)
                    Console.WriteLine(VolumeFreeSpace.DescribeChange(freeBefore, VolumeFreeSpace.Capture()));
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  执行失败: {ex.Message}");
                continue;
            }

            PrintReport(report, rule.EffectiveAction(forcePermanent));
            if (rule.Kind == RuleAction.EmptyRecycleBin && !report.OverallOk)
                return 1;
        }
        if (freeBefore is not null)
            Console.WriteLine(VolumeFreeSpace.DescribeChange(freeBefore, VolumeFreeSpace.Capture()));
        return 0;
    }

    private static void PrintReport(CleanupReport report, RuleAction action)
    {
        var result = action switch
        {
            RuleAction.Recycle => $"，已移入回收站 {SizeFormat.Human(report.BytesDeleted)}",
            RuleAction.Permanent => $"，已永久删除文件 {SizeFormat.Human(report.BytesDeleted)}",
            RuleAction.EmptyRecycleBin when report.OkCount > 0 => "，已清空回收站",
            _ => "",
        };
        Console.WriteLine($"  结果: 成功 {report.OkCount} 项，失败 {report.FailCount} 项{result}");
        foreach (var item in report.Items.Where(i => !i.Ok).Take(10))
            Console.WriteLine($"    ✗ {item.Path} — {item.Error}");
        if (report.CommandOutput is { Length: > 0 } output)
        {
            Console.WriteLine("  命令输出:");
            foreach (var line in output.Split('\n').Take(20))
                Console.WriteLine($"    {line.TrimEnd()}");
        }
        if (!string.IsNullOrEmpty(report.LogFile))
            Console.WriteLine($"  审计日志: {report.LogFile}");
        else if (!string.IsNullOrEmpty(report.LogError))
            Console.WriteLine($"  ⚠ {report.LogError}——本次清理未留下审计记录！");
    }

    // ---------- helpers ----------

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : "…" + s[^max..];
    }

    private static int ParseIntOption(string name, string value)
        => int.TryParse(value, out var v) && v > 0
            ? v
            : throw new ArgumentException($"选项 {name} 的值无效: \"{value}\"（需要正整数）");

    private static double ParseDoubleOption(string name, string value)
        => double.TryParse(value, out var v) && v >= 0
            ? v
            : throw new ArgumentException($"选项 {name} 的值无效: \"{value}\"（需要非负数字）");

    private static int PrintHelp()
    {
        Console.WriteLine("""
            DiskSense — 磁盘占用分析与清理工具

            用法:
              disksense --version                   显示版本与本机构建号
              disksense volumes                     列出所有卷的容量
              disksense scan <路径> [选项]           扫描磁盘占用
              disksense analyze <盘符或路径> [--from-snapshot latest|<id>]
                                             三类归因分析 + 应用体积归因（--from-snapshot 从快照载入）
              disksense suggest [--rules 目录]       干跑清理规则，给出建议清单
              disksense clean (--rule <id> | --all-safe) [选项]
              disksense snapshots (list [盘符] | show <id> | prune [盘符] [--keep N] [--yes])

            scan 选项:
              --top N        TopN 大文件数量（默认 100）
              --depth D      目录树打印深度（默认 1）
              --workers N    并行线程数（默认 = CPU 核数，上限 16）
              --threshold MB 大文件明细阈值，MB（默认 64；调小会增加内存占用）
              --json         以 JSON 输出
              --quiet        不打印进度与结果，只以退出码表示成败（定时任务用；失败为 2）
              --save         扫描后保存快照到本地缓存库（%LOCALAPPDATA%\DiskSense\cache\snapshots.db）
              --ledger       同时保存逐文件流水（隐含 --save；超大目录会增加耗时与内存）
              --incremental  以最近合格快照为基底增量重扫（隐含 --save --ledger；无合格基底自动回退全量）
              --tolerance-ms N 增量初筛的目录 mtime 容差，毫秒（默认 50，范围 10–2000）
              --verbose      打印增量诊断（初筛/重扫/复用/疑似跨源偏差）与回退原因

            clean 选项:
              --rule <id>    清理指定规则
              --all-safe     执行可批量移入回收站的安全级规则
              --dry-run      只统计不删除
              --yes          跳过常规交互确认（清空回收站仍须确认）
              --permanent    把 --rule 指定的回收站规则改为永久删除
              --rules 目录   自定义规则目录（默认随程序分发的 rules/）
            """);
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
