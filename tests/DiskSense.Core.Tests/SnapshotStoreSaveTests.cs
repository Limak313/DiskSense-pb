using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>S3 验收：Save 单事务入库（树/明细/统计/流水/卷元数据）+ 按卷 prune。</summary>
public class SnapshotStoreSaveTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbDir;
    private string DbPath => Path.Combine(_dbDir, "snapshots.db");

    public SnapshotStoreSaveTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "disksense-tests-" + Guid.NewGuid().ToString("N"));
        _dbDir = Path.Combine(Path.GetTempPath(), "disksense-tests-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_dbDir); // 库目录在扫描树外，避免 _db 被扫进快照
    }

    public void Dispose()
    {
        TestTrees.TryDeleteTree(_root);
        TestTrees.TryDeleteTree(_dbDir);
    }

    private static void WriteFile(string path, int bytes)
        => File.WriteAllBytes(path, new byte[bytes]);

    [Fact]
    public void Save_CancellationDuringLedgerWrite_RollsBackOnlyTheNewSnapshot()
    {
        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);
        var baseline = store.Save(result);
        using var cancellation = new CancellationTokenSource();
        var records = new CancellingLedger(result.Root, cancellation);

        Assert.ThrowsAny<OperationCanceledException>(() => store.Save(result, ledgerRecords: records, ct: cancellation.Token));

        Assert.Equal(baseline.SnapshotId, Assert.Single(store.List()).SnapshotId);
        var loaded = Assert.IsType<ScanResult>(store.Load(baseline.SnapshotId, result.RootPath).Result);
        Assert.Equal(result.TotalFiles, loaded.TotalFiles);
        store.Save(result);
        Assert.Equal(2, store.List().Count);
    }

    private sealed class CancellingLedger(DirNode root, CancellationTokenSource cancellation) : IReadOnlyList<FileRecord>
    {
        public int Count => 1;
        public FileRecord this[int index] => new(root, "a.txt", 25, 4096, DateTime.UtcNow, FileAttributes.Normal, false);
        public IEnumerator<FileRecord> GetEnumerator()
        {
            cancellation.Cancel();
            yield return this[0];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>布局: root\a.txt(25)  root\dirA\a1.txt(100)  root\dirA\sub\a2.txt(50)  root\link → root\dirA (junction)。</summary>
    private (ScanResult Result, int ExpectedDirs) ScanSample(bool withJunction)
    {
        WriteFile(Path.Combine(_root, "a.txt"), 25);
        Directory.CreateDirectory(Path.Combine(_root, "dirA", "sub"));
        WriteFile(Path.Combine(_root, "dirA", "a1.txt"), 100);
        WriteFile(Path.Combine(_root, "dirA", "sub", "a2.txt"), 50);

        if (withJunction)
        {
            var link = Path.Combine(_root, "link");
            var made = RunCmd($"mklink /J \"{link}\" \"{Path.Combine(_root, "dirA")}\"");
            Assert.True(made, "junction 创建失败（测试环境应支持）");
        }

        var result = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10 });
        return (result, withJunction ? 4 : 3);
    }

    [Fact]
    public void Save_PersistsTree_TopFiles_ExtStats_InSingleTransaction()
    {
        var (result, expectedDirs) = ScanSample(withJunction: true);
        var store = new SnapshotStore(DbPath);

        var info = store.Save(result);

        // 返回值计数
        Assert.Equal(1, info.SnapshotId);
        Assert.Equal(expectedDirs, info.DirRows);          // 根 + dirA + sub + link
        Assert.Equal(3, info.TopFileRows);                 // 三个文件全部 ≥ 10 字节阈值
        Assert.Equal(1, info.ExtStatRows);                 // 只有 .txt
        Assert.Equal(0, info.FileRecordRows);              // 未开 ledger
        Assert.Empty(info.PrunedSnapshotIds);

        using var conn = OpenRaw();

        // 快照头：总计与扫描结果一致
        Assert.Equal(result.TotalLogical, Scalar(conn, "SELECT total_logical FROM snapshots WHERE snapshot_id=1"));
        Assert.Equal(result.TotalAllocated, Scalar(conn, "SELECT total_allocated FROM snapshots WHERE snapshot_id=1"));
        Assert.Equal(result.TotalFiles, Scalar(conn, "SELECT file_count FROM snapshots WHERE snapshot_id=1"));
        Assert.Equal(result.TotalDirs, Scalar(conn, "SELECT dir_count FROM snapshots WHERE snapshot_id=1"));
        Assert.Equal(1L, Scalar(conn, "SELECT has_ext_stats FROM snapshots WHERE snapshot_id=1"));
        Assert.Equal(0L, Scalar(conn, "SELECT ledger_enabled FROM snapshots WHERE snapshot_id=1"));
        Assert.NotEmpty((string)Scalar(conn, "SELECT scanner_version FROM snapshots WHERE snapshot_id=1")!);
        Assert.True((long)Scalar(conn, "SELECT cluster_size FROM snapshots WHERE snapshot_id=1") > 0);
        Assert.True((long)Scalar(conn, "SELECT workers FROM snapshots WHERE snapshot_id=1") >= 1);

        // 目录行：link 为 reparse 且不穿透（tree_logical=0）；dirA 子树 = 150
        Assert.Equal(1L, Scalar(conn, "SELECT is_reparse FROM dirs WHERE snapshot_id=1 AND name='link'"));
        Assert.Equal(0L, Scalar(conn, "SELECT tree_logical FROM dirs WHERE snapshot_id=1 AND name='link'"));
        Assert.Equal(150L, Scalar(conn, "SELECT tree_logical FROM dirs WHERE snapshot_id=1 AND name='dirA'"));
        Assert.Equal(50L, Scalar(conn, "SELECT tree_logical FROM dirs WHERE snapshot_id=1 AND name='sub'"));
        // 根节点 dir_id=1、无父
        Assert.Equal(1L, Scalar(conn, "SELECT dir_id FROM dirs WHERE snapshot_id=1 AND name=''"));
        Assert.True(Scalar(conn, "SELECT parent_dir_id FROM dirs WHERE snapshot_id=1 AND name=''") is DBNull);
        // 目录 mtime 已入库
        Assert.True(Scalar(conn, "SELECT modified_utc FROM dirs WHERE snapshot_id=1 AND name='dirA'") is long);

        // TopFiles 与扩展名统计
        Assert.Equal(3L, Scalar(conn, "SELECT count(*) FROM top_files WHERE snapshot_id=1"));
        Assert.Equal(100L, Scalar(conn, "SELECT logical_size FROM top_files WHERE snapshot_id=1 AND name='a1.txt'"));
        Assert.Equal(3L, Scalar(conn, "SELECT files FROM ext_stats WHERE snapshot_id=1 AND ext='.txt'"));
        Assert.Equal(175L, Scalar(conn, "SELECT logical_size FROM ext_stats WHERE snapshot_id=1 AND ext='.txt'"));

        // 卷身份：盘符大写规范化，且序列号已采集（本机 C: 必有）
        var volumeRoot = Path.GetPathRoot(_root)!.ToUpperInvariant();
        Assert.Equal(volumeRoot, Scalar(conn, "SELECT root_path FROM volumes WHERE volume_id=1"));
        Assert.True(Scalar(conn, "SELECT serial_number FROM volumes v JOIN snapshots s ON s.volume_id=v.volume_id WHERE s.snapshot_id=1") is not DBNull);
    }

    [Fact]
    public void Save_WithLedger_WritesFileRecordsAndHeaderCount()
    {
        var sink = new CollectSink();
        WriteFile(Path.Combine(_root, "a.txt"), 25);
        Directory.CreateDirectory(Path.Combine(_root, "dirA"));
        WriteFile(Path.Combine(_root, "dirA", "a1.txt"), 100);
        var result = new Scanner().Scan(_root, new ScanOptions
        {
            LargeFileThresholdBytes = 10,
            FileSink = sink,
        });

        var store = new SnapshotStore(DbPath);
        var info = store.Save(result, ledgerRecords: sink.Records);

        Assert.Equal(2, info.FileRecordRows);
        using var conn = OpenRaw();
        Assert.Equal(2L, Scalar(conn, "SELECT count(*) FROM file_records WHERE snapshot_id=1"));
        Assert.Equal(1L, Scalar(conn, "SELECT ledger_enabled FROM snapshots WHERE snapshot_id=1"));
        Assert.Equal(2L, Scalar(conn, "SELECT file_records_count FROM snapshots WHERE snapshot_id=1"));
        // 流水归属正确：a1.txt 挂在 dirA 名下
        Assert.Equal(1L, Scalar(conn, """
            SELECT count(*) FROM file_records f
            JOIN dirs d ON d.snapshot_id=f.snapshot_id AND d.dir_id=f.dir_id
            WHERE f.snapshot_id=1 AND f.name='a1.txt' AND d.name='dirA'
            """));
    }

    [Fact]
    public void Save_Repeatedly_PrunesToDefaultKeepPerVolume_WithCascade()
    {
        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);
        var volumeRoot = Path.GetPathRoot(_root)!.ToUpperInvariant();
        var keep = SnapshotStore.DefaultKeep;

        SnapshotSaveInfo? infoFirstPrune = null;
        for (int i = 1; i <= keep + 2; i++)
        {
            var info = store.Save(result);
            if (i == keep + 1) infoFirstPrune = info;
            if (i == keep + 2)
            {
                // 第 keep+1 份已删 [1]，此处再删最旧的 [2]
                Assert.Equal(new long[] { 2 }, info.PrunedSnapshotIds);
            }
        }
        Assert.Equal(new long[] { 1 }, infoFirstPrune!.PrunedSnapshotIds);

        // 每卷只剩 DefaultKeep 份，子表级联清除
        Assert.Equal(keep, store.List(volumeRoot).Count);
        using var conn = OpenRaw();
        Assert.Equal((long)keep, Scalar(conn, "SELECT count(*) FROM snapshots"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM dirs WHERE snapshot_id IN (1,2)"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM top_files WHERE snapshot_id IN (1,2)"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM ext_stats WHERE snapshot_id IN (1,2)"));
        // 剩余 DefaultKeep 份的子表完好
        Assert.Equal((long)keep * 3, Scalar(conn, "SELECT count(*) FROM top_files"));  // keep 份 × 3 文件
    }

    // ---------- 近重复抑制（只给自动保存用） ----------

    [Fact]
    public void Save_WithAutoPolicy_SkipsNearIdenticalRecentFullSnapshot()
    {
        var (result, expectedDirs) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);

        var first = store.Save(result);
        var second = store.Save(result, policy: new SnapshotSavePolicy(SnapshotDedupePolicy.Auto));

        Assert.True(second.Deduped);
        Assert.Equal(first.SnapshotId, second.SnapshotId);   // 沿用第一份
        Assert.Equal(0, second.DirRows);                     // 一行都没写
        Assert.Empty(second.PrunedSnapshotIds);
        Assert.Single(store.List());
        using var conn = OpenRaw();
        Assert.Equal(1L, Scalar(conn, "SELECT count(*) FROM snapshots"));
        Assert.Equal(expectedDirs, (int)(long)Scalar(conn, "SELECT count(*) FROM dirs WHERE snapshot_id=1"));
    }

    [Fact]
    public void Save_WithoutPolicy_AlwaysWrites()
    {
        // 不传策略 = 老的"给什么写什么"语义，供显式保存/测试使用
        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);
        store.Save(result);
        var second = store.Save(result);
        Assert.False(second.Deduped);
        Assert.Equal(2, second.SnapshotId);
        Assert.Equal(2, store.List().Count);
    }

    [Fact]
    public void Save_WithPolicy_SavesWhenTotalsDifferBeyondTolerance()
    {
        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);
        store.Save(result);

        WriteFile(Path.Combine(_root, "big.bin"), 1024);   // 总量变化 1KB
        var changed = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10 });

        // 容差全为 0、窗口 10 分钟：差 1 字节也得写
        var strict = new SnapshotDedupePolicy(TimeSpan.FromMinutes(10), 0, 0, 0, 0);
        var info = store.Save(changed, policy: new SnapshotSavePolicy(strict));

        Assert.False(info.Deduped);
        Assert.Equal(2, info.SnapshotId);
    }

    [Fact]
    public void Save_WithPolicy_SavesWhenExistingSnapshotOlderThanWindow()
    {
        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);
        store.Save(result);
        Thread.Sleep(80);   // 让库里的那份"变老"

        var info = store.Save(result, policy: new SnapshotSavePolicy(
            new SnapshotDedupePolicy(TimeSpan.FromMilliseconds(40), 1.0, 0, 1.0, 0)));

        Assert.False(info.Deduped);
        Assert.Equal(2, info.SnapshotId);
    }

    [Fact]
    public void Save_WithPolicy_SavesWhenLedgerFlagDiffers()
    {
        // 第一份没流水、第二份带流水：采集口径不同，不能互相顶替
        WriteFile(Path.Combine(_root, "a.txt"), 25);
        var plain = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10 });
        var store = new SnapshotStore(DbPath);
        store.Save(plain);

        var sink = new CollectSink();
        var withLedger = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10, FileSink = sink });
        var info = store.Save(withLedger, ledgerRecords: sink.Records, policy: new SnapshotSavePolicy(SnapshotDedupePolicy.Auto));

        Assert.False(info.Deduped);
        Assert.Equal(2, info.SnapshotId);
        Assert.Equal(1, info.FileRecordRows);
    }

    [Fact]
    public void Save_WithRequireVolumeRoot_RefusesSubDirectoryScan()
    {
        // 子目录扫描落库会按卷归组、并参与每卷保留策略，会挤掉整卷快照
        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);
        Assert.False(SnapshotStore.IsVolumeRoot(_root));

        var ex = Assert.Throws<InvalidOperationException>(
            () => store.Save(result, policy: SnapshotSavePolicy.Auto));
        Assert.Contains("不是卷根", ex.Message);
        Assert.Empty(store.List());
    }

    [Fact]
    public void IsVolumeRoot_AcceptsDriveRoot_RejectsSubPath()
    {
        var root = Path.GetPathRoot(_root)!;
        Assert.True(SnapshotStore.IsVolumeRoot(root));
        Assert.True(SnapshotStore.IsVolumeRoot(root.TrimEnd('\\')));   // "C:" 也算卷根
        Assert.False(SnapshotStore.IsVolumeRoot(_root));
        Assert.False(SnapshotStore.IsVolumeRoot(Path.GetDirectoryName(_root)!));
    }

    // ---------- 单份删除（快照管理页 v1.1） ----------

    [Fact]
    public void Delete_RemovesSnapshotAndCascadesChildren()
    {
        var (result, _) = ScanSample(withJunction: true);
        var store = new SnapshotStore(DbPath);
        var info = store.Save(result);
        Assert.True(info.DirRows > 0 && info.TopFileRows > 0);

        Assert.True(store.Delete(info.SnapshotId));
        Assert.Empty(store.List());

        using var conn = OpenRaw();
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM snapshots"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM dirs"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM top_files"));
        Assert.Equal(0L, Scalar(conn, "SELECT count(*) FROM ext_stats"));
        Assert.False(store.Delete(info.SnapshotId));   // 已不存在
    }

    [Fact]
    public void Delete_UnknownId_ReturnsFalse_KeepsOtherSnapshots()
    {
        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);
        var info = store.Save(result);

        Assert.False(store.Delete(9999));
        Assert.Single(store.List());
        Assert.Equal(info.SnapshotId, store.List()[0].SnapshotId);
    }

    [Fact]
    public void DefaultDbPath_HonorsEnvOverride()
    {
        var previous = Environment.GetEnvironmentVariable("DISKSENSE_SNAPSHOT_DB");
        var overridePath = Path.Combine(_dbDir, "override.db");
        try
        {
            Environment.SetEnvironmentVariable("DISKSENSE_SNAPSHOT_DB", overridePath);
            Assert.Equal(overridePath, SnapshotPaths.DefaultDbPath);
            Assert.Equal(overridePath, new SnapshotStore().DbPath);   // 默认构造也走覆盖
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISKSENSE_SNAPSHOT_DB", previous);
        }
    }

    [Fact]
    public void List_ReturnsNewestFirst_WithParsedFields()
    {        var (result, _) = ScanSample(withJunction: false);
        var store = new SnapshotStore(DbPath);

        var before = DateTime.UtcNow.AddSeconds(-1);
        store.Save(result);
        var after = DateTime.UtcNow.AddSeconds(1);

        var list = store.List();
        Assert.Single(list);
        var s = list[0];
        Assert.Equal(1, s.SnapshotId);
        Assert.Equal("full", s.Kind);
        Assert.True(s.CreatedUtc >= before && s.CreatedUtc <= after);
        Assert.Equal(result.TotalLogical, s.TotalLogical);
        Assert.True(s.HasExtStats);
        Assert.False(s.LedgerEnabled);
        Assert.Null(s.FileRecordsCount);
        Assert.NotEmpty(s.ScannerVersion);
    }

    private SqliteConnection OpenRaw()
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        conn.Open();
        return conn;
    }

    private static object Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()!;
    }

    private static bool RunCmd(string arguments)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {arguments}",
            CreateNoWindow = true,
            UseShellExecute = false,
        });
        p!.WaitForExit(10_000);
        return p.ExitCode == 0;
    }

    private sealed class CollectSink : IFileRecordSink
    {
        private readonly object _lock = new();
        public List<FileRecord> Records { get; } = new();

        public void Emit(in FileRecord record)
        {
            lock (_lock) Records.Add(record);
        }
    }
}
