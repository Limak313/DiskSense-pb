using System.Diagnostics;
using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>v2 增量重扫验收：T-Inc 黄金等价、B1 边界钉死、资格闸与回退、链深、取消、性能哨兵。</summary>
public class SnapshotIncrementalTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbDir;

    public SnapshotIncrementalTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "disksense-tests-" + Guid.NewGuid().ToString("N"));
        _dbDir = Path.Combine(Path.GetTempPath(), "disksense-tests-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_dbDir);
    }

    public void Dispose()
    {
        TestTrees.TryDeleteTree(_root);
        TestTrees.TryDeleteTree(_dbDir);
    }

    private string DbPath => Path.Combine(_dbDir, "snapshots.db");

    /// <summary>基底树：a.txt(25) dirA\a1.txt(100) dirA\sub\a2.txt(50) dirB\keep.txt(30) temp\junk.txt(11) [jlink→dirB]。</summary>
    private void BuildBaseTree()
    {
        File.WriteAllBytes(Path.Combine(_root, "a.txt"), new byte[25]);
        Directory.CreateDirectory(Path.Combine(_root, "dirA", "sub"));
        Directory.CreateDirectory(Path.Combine(_root, "dirB"));
        Directory.CreateDirectory(Path.Combine(_root, "temp"));
        File.WriteAllBytes(Path.Combine(_root, "dirA", "a1.txt"), new byte[100]);
        File.WriteAllBytes(Path.Combine(_root, "dirA", "sub", "a2.txt"), new byte[50]);
        File.WriteAllBytes(Path.Combine(_root, "dirB", "keep.txt"), new byte[30]);
        File.WriteAllBytes(Path.Combine(_root, "temp", "junk.txt"), new byte[11]);

        var link = Path.Combine(_root, "jlink");
        Assert.True(TestTrees.RunCmd($"mklink /J \"{link}\" \"{Path.Combine(_root, "dirB")}\""),
            "junction 创建失败（测试环境应支持）");
    }

    /// <summary>全量扫描 + ledger 保存（v2 写入：ext 非空）。</summary>
    private ScanResult ScanAndSaveFull(SnapshotStore store)
    {
        var records = new List<FileRecord>();
        var options = new ScanOptions { LargeFileThresholdBytes = 10, FileSink = new FileRecordBuffer(records) };
        var result = new Scanner().Scan(_root, options);
        store.Save(result, options, records);
        return result;
    }

    // ---------- T-Inc1 黄金等价 ----------

    [Fact]
    public void Incremental_MatchesFreshFullScan_AfterDirectoryVisibleChanges()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store); // 基底 #1

        // 变更集（全部经目录 mtime 可见）：加、删、删+重建、新子树、删子树、改名、改名后深层加文件
        File.WriteAllBytes(Path.Combine(_root, "added.txt"), new byte[77]);
        File.Delete(Path.Combine(_root, "a.txt"));
        File.Delete(Path.Combine(_root, "dirA", "a1.txt"));
        File.WriteAllBytes(Path.Combine(_root, "dirA", "a1.txt"), new byte[140]);
        File.WriteAllBytes(Path.Combine(_root, "dirA", "newinA.txt"), new byte[64]);
        Directory.CreateDirectory(Path.Combine(_root, "newSub", "deep"));
        File.WriteAllBytes(Path.Combine(_root, "newSub", "n1.txt"), new byte[21]);
        File.WriteAllBytes(Path.Combine(_root, "newSub", "deep", "d1.bin"), new byte[88]);
        TestTrees.TryDeleteTree(Path.Combine(_root, "temp")); // 删子树
        Directory.Move(Path.Combine(_root, "dirA", "sub"), Path.Combine(_root, "dirA", "renamed"));
        File.WriteAllBytes(Path.Combine(_root, "dirA", "renamed", "d2.txt"), new byte[15]);

        var incr = store.TryIncrementalRescan(_root);
        Assert.NotNull(incr);
        var incId = incr.Info.SnapshotId;

        // 对照组：变更后树的现场全量（另一库）
        var fullDb = Path.Combine(_dbDir, "full.db");
        var store2 = new SnapshotStore(fullDb);
        var fullResult = ScanAndSaveFull(store2);

        // 增量 vs 现场全量：dirs / file_records / ext_stats 逐项相等
        using var c1 = OpenRaw(DbPath);
        using var c2 = OpenRaw(fullDb);
        var dirRowsInc = DirRows(c1, incId);
        var dirRowsFull = DirRows(c2, 1);
        var missing = dirRowsFull.Keys.Except(dirRowsInc.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var extra = dirRowsInc.Keys.Except(dirRowsFull.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"keys 不等: 缺 {string.Join(" | ", missing.Take(6))} 多 {string.Join(" | ", extra.Take(6))}");
        foreach (var k in dirRowsFull.Keys)
        {
            var f = dirRowsFull[k];
            var i = dirRowsInc[k];
            // mtime 单独按容差比较（两次扫描间新写目录可有毫秒级读取噪声）；其余字段严格相等
            Assert.True(
                f.Name == i.Name && f.Dl == i.Dl && f.Da == i.Da && f.Df == i.Df && f.Dd == i.Dd
                && f.Tl == i.Tl && f.Ta == i.Ta && f.Tf == i.Tf && f.Td == i.Td
                && f.Rp == i.Rp && f.Ia == i.Ia && f.Hc == i.Hc
                && Math.Abs((f.Mtime ?? 0) - (i.Mtime ?? 0)) <= TimeSpan.FromSeconds(2).Ticks,
                $"dirs 行不等 @ {k}: full={f} inc={i}");
        }

        var filesInc = EffectiveFileRows(store, incId);
        var filesFull = FileRows(c2, 1);
        Assert.Equal(filesFull, filesInc);

        var extInc = ExtRows(c1, incId);
        var extFull = ExtRows(c2, 1);
        Assert.Equal(extFull, extInc);

        // 内存结果同构 + provenance
        Assert.Equal(fullResult.TotalLogical, incr.Result.TotalLogical);
        Assert.Equal(fullResult.TotalFiles, incr.Result.TotalFiles);
        Assert.Equal(fullResult.TotalDirs, incr.Result.TotalDirs);
        Assert.Equal("incremental", (string?)Scalar(c1, $"SELECT kind FROM snapshots WHERE snapshot_id={incId}"));
        Assert.Equal(1L, Scalar(c1, $"SELECT base_snapshot_id FROM snapshots WHERE snapshot_id={incId}"));
    }

    // ---------- T-Inc2 零变更 ----------

    [Fact]
    public void Incremental_ZeroChange_OnlyRootRescanned_DataEqualsBase()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        var baseResult = ScanAndSaveFull(store);

        var incr = store.TryIncrementalRescan(_root);
        Assert.NotNull(incr);

        // 根恒重枚举（发现性起点），其余目录全部复用
        Assert.Equal(1L, Scalar("SELECT rescan_dirs FROM snapshots WHERE kind='incremental'"));
        Assert.Equal(baseResult.TotalLogical, incr.Result.TotalLogical);
        Assert.Equal(baseResult.TotalFiles, incr.Result.TotalFiles);

        // 复用路径的 file_records 经 SQL 复制后与基底一致
        Assert.Equal(baseResult.TotalFiles, incr.Result.ExtensionStats!.Values.Sum(v => v.Files));
    }

    // ---------- T-Inc3 深层变更传播 ----------

    [Fact]
    public void Incremental_DeepChange_RescansOnlyDeepDirAndRoot()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store);

        File.WriteAllBytes(Path.Combine(_root, "dirA", "sub", "extra.txt"), new byte[9]);

        var incr = store.TryIncrementalRescan(_root);
        Assert.NotNull(incr);
        // 根（恒重枚举）+ sub（变更目录）；dirA/dirB 复用；总 = 基底 216 + 9
        Assert.Equal(2L, Scalar("SELECT rescan_dirs FROM snapshots WHERE kind='incremental'"));
        Assert.Equal(225, incr.Result.TotalLogical);
    }

    // ---------- T-Inc4 B1 边界钉死：就地改写保留旧值 ----------

    [Fact]
    public void Incremental_InPlaceRewrite_KeepsBaseValue_ByDesign()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store);

        // 就地改写：文件 mtime 变、父目录 mtime 不变 → 增量保留旧值（设计文档 §5 B1）
        File.WriteAllBytes(Path.Combine(_root, "dirB", "keep.txt"), new byte[300]);

        var incr = store.TryIncrementalRescan(_root);
        Assert.NotNull(incr);
        Assert.Equal(1L, Scalar("SELECT rescan_dirs FROM snapshots WHERE kind='incremental'")); // 仅根
        Assert.Equal(30, FileRecordSize(incr.Info.SnapshotId, "keep.txt")); // 旧值保留，行为确定
    }

    // ---------- T-Inc7/8 资格闸与回退 ----------

    [Fact]
    public void Incremental_WithoutLedger_FallsBackToNull()
    {
        var store = new SnapshotStore(DbPath);
        var options = new ScanOptions { LargeFileThresholdBytes = 10 }; // 无 FileSink
        var result = new Scanner().Scan(_root, options);
        store.Save(result, options); // ledger_enabled=0

        Assert.Null(store.TryIncrementalRescan(_root));
    }

    [Fact]
    public void Incremental_ScannerVersionMismatch_FallsBackToNull()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store);
        Assert.NotNull(store.GetLatestIncrementalBase(_root)); // 前提：这份基底本来合格

        // 改成"上一代扫描器"留下的版本：闸 3 必须拒绝，绝不能拿旧语义的树做基底
        using (var conn = new SqliteConnection($"Data Source={DbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE snapshots SET scanner_version = 'scan.1'";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        Assert.Null(store.GetLatestIncrementalBase(_root));
        Assert.Null(store.TryIncrementalRescan(_root));
    }

    [Fact]
    public void Incremental_DifferentRoot_FallsBackToNull()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store);

        var other = Path.Combine(_root, "dirA"); // 同卷不同根
        Assert.Null(store.TryIncrementalRescan(other));
    }

    // ---------- T-Inc11 链深上限 ----------

    [Fact]
    public void Incremental_ChainDepthLimit_ReachedThenFallsBack()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store); // 链深 0

        // 链深 1..4 可继续（<5），产生链深 5；基底链深 5 时回退
        for (int i = 1; i <= 5; i++)
        {
            File.WriteAllBytes(Path.Combine(_root, "churn.txt"), new byte[i]); // 每轮给根一点变化
            var incr = store.TryIncrementalRescan(_root);
            Assert.NotNull(incr);
            Assert.Equal(i, ScalarInt("SELECT chain_depth FROM snapshots WHERE kind='incremental' ORDER BY snapshot_id DESC LIMIT 1"));
        }
        Assert.Null(store.TryIncrementalRescan(_root)); // 链深 5 已到上限
    }

    // ---------- T-Inc13 取消零落库 ----------

    [Fact]
    public void Incremental_Cancelled_LeavesNoSnapshot()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(
            () => store.TryIncrementalRescan(_root, null, cts.Token));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM snapshots")); // 零落库
    }

    // ---------- T-Inc16 性能哨兵 ----------

    [Fact]
    [Trait("Category", "Perf")]
    public void Perf_IncrementalBeatsFull_AtSmallChangeRatio()
    {
        // 1000 目录 × 50 文件 = 5 万文件；改动 50 个目录（5%）
        for (int i = 0; i < 1000; i++)
        {
            var d = Path.Combine(_root, "d" + i);
            Directory.CreateDirectory(d);
            for (int j = 0; j < 50; j++)
                File.WriteAllBytes(Path.Combine(d, "f" + j + ".bin"), new byte[64]);
        }
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store); // 基底

        for (int i = 0; i < 50; i++)
        {
            var d = Path.Combine(_root, "d" + i);
            File.Delete(Path.Combine(d, "f0.bin"));
            File.WriteAllBytes(Path.Combine(d, "new.bin"), new byte[32]);
        }

        // 对照组：现场全量（含保存，与增量同口径，独立库免 prune 干扰基底）
        var fullDb = Path.Combine(_dbDir, "full.db");
        var store2 = new SnapshotStore(fullDb);
        var fullResult = ScanAndSaveFullOn(store2); // 扫描阶段耗时取 result.Elapsed（与增量同口径，均不含落库）

        var swIncr = Stopwatch.StartNew();
        var incr = store.TryIncrementalRescan(_root);
        swIncr.Stop();

        Assert.NotNull(incr);
        Assert.Equal(fullResult.TotalLogical, incr.Result.TotalLogical);
        Assert.Equal(fullResult.TotalFiles, incr.Result.TotalFiles);

        // 重扫目录数确定：50 变更 + 根；若超出，采样诊断 mtime 差异模式
        var rescanDirs = Convert.ToInt64(Scalar("SELECT rescan_dirs FROM snapshots WHERE kind='incremental'"));
        if (rescanDirs is < 51 or > 60)
        {
            using var conn = OpenRaw(DbPath);
            var stored = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT path, modified_utc FROM dirs WHERE snapshot_id = 1";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    stored[r.GetString(0)] = r.IsDBNull(1) ? 0 : r.GetInt64(1);
            }
            int diff = 0, nullMtime = 0;
            var samples = new List<string>();
            foreach (var (path, storedTicks) in stored)
            {
                DateTime? fresh;
                try
                {
                    var m = Directory.GetLastWriteTimeUtc(System.IO.Path.Join(path, ""));
                    fresh = m == default ? null : m;
                }
                catch { fresh = null; }
                if (fresh is null) { nullMtime++; continue; }
                if (fresh.Value.Ticks != storedTicks)
                {
                    diff++;
                    if (samples.Count < 5)
                        samples.Add($"{path}: stored={storedTicks} fresh={fresh.Value.Ticks} delta={fresh.Value.Ticks - storedTicks}");
                }
            }
            throw new Exception($"DIAG-RESCAN rescan={rescanDirs} diffDirs={diff} nullMtime={nullMtime} | {string.Join(" || ", samples)}");
        }
        Assert.InRange(rescanDirs, 51, 60);

        // 扫描阶段（初筛+重扫+装配）应显著快于全量枚举；总耗时含落库在信息里参考
        Assert.True(incr.Result.Elapsed < fullResult.Elapsed,
            $"增量扫描阶段 {incr.Result.Elapsed.TotalMilliseconds:F0}ms 应快于全量扫描 {fullResult.Elapsed.TotalMilliseconds:F0}ms" +
            $"（总耗时：增量 {swIncr.Elapsed.TotalMilliseconds:F0}ms）");
    }

    /// <summary>全量扫描+ledger 保存（指定库，供同口径计时对照）。</summary>
    private ScanResult ScanAndSaveFullOn(SnapshotStore store)
    {
        var records = new List<FileRecord>();
        var options = new ScanOptions { LargeFileThresholdBytes = 10, FileSink = new FileRecordBuffer(records) };
        var result = new Scanner().Scan(_root, options);
        store.Save(result, options, records);
        return result;
    }

    // ---------- 助手 ----------

    private SqliteConnection OpenRaw(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        conn.Open();
        return conn;
    }

    private object Scalar(string sql)
    {
        using var conn = OpenRaw(DbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()!;
    }

    private static object Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()!;
    }

    private int ScalarInt(string sql) => Convert.ToInt32(Scalar(sql));

    private int FileRecordSize(long snapshotId, string fileName)
    {
        var store = new SnapshotStore(DbPath);
        return Convert.ToInt32(store.ReadEffectiveFileRecords(snapshotId)
            .Single(r => string.Equals(r.Name, fileName, StringComparison.OrdinalIgnoreCase)).LogicalSize);
    }

    private static Dictionary<string, (string Name, long Dl, long Da, long Df, long Dd, long Tl, long Ta, long Tf, long Td, int Rp, int Ia, int Hc, long? Mtime)> DirRows(
        SqliteConnection conn, long sid)
    {
        var map = new Dictionary<string, (string, long, long, long, long, long, long, long, long, int, int, int, long?)>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT path, name, direct_logical, direct_allocated, direct_files, direct_dirs,
                   tree_logical, tree_allocated, tree_files, tree_dirs,
                   is_reparse, is_inaccessible, has_cloud, modified_utc
            FROM dirs WHERE snapshot_id = $sid
            """;
        cmd.Parameters.AddWithValue("$sid", sid);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(0)] = (
                r.GetString(1),
                r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9),
                r.GetInt64(10) != 0 ? 1 : 0, r.GetInt64(11) != 0 ? 1 : 0, r.GetInt64(12) != 0 ? 1 : 0,
                r.IsDBNull(13) ? null : r.GetInt64(13));
        }
        return map;
    }

    // ---------- B3 容差可配置 + 诊断 ----------

    [Fact]
    public void Diagnostics_Echo_Effective_Tolerance_And_Counts()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store);

        var options = new ScanOptions { MtimeToleranceSeconds = 0.2 };
        var attempt = store.TryIncrementalRescanDetailed(_root, options);

        Assert.NotNull(attempt.Result);
        Assert.Equal(SnapshotStore.IncrementalFallbackReason.None, attempt.FallbackReason);
        var d = attempt.Result!.Diagnostics;
        Assert.NotNull(d);
        Assert.Equal(0.2, d!.MtimeToleranceSeconds, 6);
        Assert.True(d.InitialFilterDirs > 0, "初筛目录数应大于 0");
        // 未改动树的差异应全部落在容差内：可能为 0，也可能因两个读数来源差几毫秒而为个位数；
        // 关键约束是不得超过初筛目录数（否则说明容差判定方向反了）
        Assert.InRange(d.SuspectedSkewDirs, 0, d.InitialFilterDirs);
        Assert.True(d.RescannedDirs + d.ReusedDirs > 0);
        Assert.Contains("容差 200ms", attempt.Result.Provenance);
    }

    [Fact]
    public void Out_Of_Range_Tolerance_Is_Clamped_In_Outcome()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        ScanAndSaveFull(store);

        var attempt = store.TryIncrementalRescanDetailed(_root,
            new ScanOptions { MtimeToleranceSeconds = 99 }); // 越界：应由 ScanTuning 夹到 2s
        Assert.NotNull(attempt.Result);
        Assert.Equal(ScanTuning.MaxMtimeToleranceSeconds,
            attempt.Result!.Diagnostics!.MtimeToleranceSeconds, 6);
    }

    [Fact]
    public void Fallback_Reason_Is_NoSnapshot_On_Empty_Store()
    {
        var store = new SnapshotStore(DbPath);
        var attempt = store.TryIncrementalRescanDetailed(_root);

        Assert.Null(attempt.Result);
        Assert.Equal(SnapshotStore.IncrementalFallbackReason.NoSnapshot, attempt.FallbackReason);
        Assert.Contains("还没有可用快照", SnapshotStore.DescribeFallback(attempt.FallbackReason));
    }

    [Fact]
    public void Fallback_Reason_Is_MissingLedger_When_Base_Has_No_File_Records()
    {
        BuildBaseTree();
        var store = new SnapshotStore(DbPath);
        var options = new ScanOptions { LargeFileThresholdBytes = 10 };
        var result = new Scanner().Scan(_root, options);
        store.Save(result, options, ledgerRecords: null, policy: null);

        var attempt = store.TryIncrementalRescanDetailed(_root);

        Assert.Null(attempt.Result);
        Assert.Equal(SnapshotStore.IncrementalFallbackReason.MissingLedger, attempt.FallbackReason);
    }

    private static HashSet<(string Path, long Size, long Alloc, int Cloud, string? Ext)> FileRows(
        SqliteConnection conn, long sid)
    {
        var set = new HashSet<(string, long, long, int, string?)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.path, f.name, f.size, f.allocated, f.is_cloud, f.ext
            FROM file_records f JOIN dirs d ON d.snapshot_id = f.snapshot_id AND d.dir_id = f.dir_id
            WHERE f.snapshot_id = $sid
            """;
        cmd.Parameters.AddWithValue("$sid", sid);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var key = r.GetString(0).TrimEnd('\\') + "\\" + r.GetString(1);
            set.Add((key, r.GetInt64(2), r.GetInt64(3), r.GetInt64(4) != 0 ? 1 : 0, r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return set;
    }

    private static HashSet<(string Path, long Size, long Alloc, int Cloud, string? Ext)> EffectiveFileRows(
        SnapshotStore store, long sid)
    {
        var set = new HashSet<(string, long, long, int, string?)>();
        foreach (var r in store.ReadEffectiveFileRecords(sid))
        {
            var key = r.DirPath.TrimEnd('\\') + "\\" + r.Name;
            set.Add((key, r.LogicalSize, r.AllocatedSize, r.IsCloudPlaceholder ? 1 : 0, r.Ext));
        }
        return set;
    }

    private static Dictionary<string, (long Files, long Size)> ExtRows(SqliteConnection conn, long sid)
    {
        var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ext, files, logical_size FROM ext_stats WHERE snapshot_id = $sid";
        cmd.Parameters.AddWithValue("$sid", sid);
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
        return map;
    }
}
