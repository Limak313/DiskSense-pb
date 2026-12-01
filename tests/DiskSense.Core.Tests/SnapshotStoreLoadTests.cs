using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>S4 验收：T2 RoundTrip、T3 失效判定、缺失快照/缺失卷、T8 路径边界。</summary>
public class SnapshotStoreLoadTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbDir;

    public SnapshotStoreLoadTests()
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

    [Fact]
    public void RoundTrip_RestoresTree_TopFiles_ExtStats_Counters_AndFlags()
    {
        var result = TestTrees.ScanSample(_root, withJunction: true);
        var store = new SnapshotStore(DbPath);
        store.Save(result);

        var load = store.Load(1, _root);
        Assert.Equal(SnapshotValidity.Valid, load.Validity);
        Assert.Empty(load.StaleReasons);
        Assert.Empty(load.InvalidReasons);
        var r = load.Result!;

        // 总计
        Assert.Equal(result.RootPath, r.RootPath);
        Assert.Equal(result.TotalLogical, r.TotalLogical);
        Assert.Equal(result.TotalAllocated, r.TotalAllocated);
        Assert.Equal(result.TotalFiles, r.TotalFiles);
        Assert.Equal(result.TotalDirs, r.TotalDirs);

        // 树形：根下 dirA + link；dirA 下 sub；link 是 reparse 不穿透
        Assert.Equal(2, r.Root.Children.Count);
        var dirA = r.Root.Children.Single(c => c.Name == "dirA");
        var sub = dirA.Children.Single(c => c.Name == "sub");
        Assert.Equal(150, dirA.LogicalSize);
        Assert.Equal(50, sub.LogicalSize);
        var link = r.Root.Children.Single(c => c.Name == "link");
        Assert.True(link.IsReparsePoint);
        Assert.Empty(link.Children);
        Assert.Equal(0, link.LogicalSize);

        // LargeFiles 归属还原（含 Parent 引用）
        Assert.NotNull(dirA.LargeFiles);
        Assert.Contains(dirA.LargeFiles!, f => f.Name == "a1.txt" && f.LogicalSize == 100);
        Assert.All(dirA.LargeFiles!, f => Assert.Same(dirA, f.Parent));

        // TopFiles 重放：降序 + Parent 映射到重建后的节点
        Assert.Equal(3, r.TopFiles.Count);
        Assert.True(r.TopFiles[0].LogicalSize >= r.TopFiles[1].LogicalSize);
        Assert.True(r.TopFiles[1].LogicalSize >= r.TopFiles[2].LogicalSize);
        Assert.Same(sub, r.TopFiles.Single(f => f.Name == "a2.txt").Parent);

        // 扩展名统计
        Assert.NotNull(r.ExtensionStats);
        Assert.Equal(result.ExtensionStats![".txt"], r.ExtensionStats![".txt"]);

        // 计数器与元数据
        Assert.Equal(result.ScannedDirCount, r.ScannedDirCount);
        Assert.Equal(result.InaccessibleCount, r.InaccessibleCount);
        Assert.Equal(result.ReparseCount, r.ReparseCount);
        Assert.Equal(result.ClusterSize, r.ClusterSize);
        Assert.Equal(result.Workers, r.Workers);
        Assert.False(r.WasCancelled);
        Assert.NotNull(sub.ModifiedUtc);
    }

    [Fact]
    public void Load_Rejects_SerialMismatch_AsInvalid()
    {
        var result = TestTrees.ScanSample(_root, withJunction: false);
        new SnapshotStore(DbPath).Save(result);

        var ctx = new SnapshotContext("1.0.0", "DEADBEEF", null, DateTime.UtcNow);
        var load = new SnapshotStore(DbPath).Load(1, _root, context: ctx);

        Assert.Equal(SnapshotValidity.Invalid, load.Validity);
        Assert.Null(load.Result);
        Assert.Contains(load.InvalidReasons, s => s.Contains("序列号"));
    }

    [Fact]
    public void Load_Rejects_RootMismatch_AsInvalid()
    {
        var result = TestTrees.ScanSample(_root, withJunction: false);
        new SnapshotStore(DbPath).Save(result);

        var ctx = new SnapshotContext("1.0.0", null, null, DateTime.UtcNow);
        var load = new SnapshotStore(DbPath).Load(1, "Q:\\", context: ctx);

        Assert.Equal(SnapshotValidity.Invalid, load.Validity);
        Assert.Null(load.Result);
        Assert.Contains(load.InvalidReasons, s => s.Contains("不符"));
    }

    [Fact]
    public void Load_MarksStale_OnVersionChange_Age_AndFreeDrift()
    {
        var result = TestTrees.ScanSample(_root, withJunction: false);
        var store = new SnapshotStore(DbPath);
        store.Save(result);

        // 版本变化 → stale，但 Result 仍可用
        var stale1 = store.Load(1, _root, context: new SnapshotContext("0.0.1", null, null, DateTime.UtcNow));
        Assert.Equal(SnapshotValidity.Stale, stale1.Validity);
        Assert.NotNull(stale1.Result);
        Assert.Contains(stale1.StaleReasons, s => s.Contains("版本"));

        // 超 7 天 → stale
        var stale2 = store.Load(1, _root, context: new SnapshotContext("1.0.0", null, null, DateTime.UtcNow.AddDays(8)));
        Assert.Equal(SnapshotValidity.Stale, stale2.Validity);
        Assert.Contains(stale2.StaleReasons, s => s.Contains("天"));

        // 剩余空间剧变（1 字节 vs 保存时的真实剩余量）→ stale
        var stale3 = store.Load(1, _root, context: new SnapshotContext("1.0.0", null, 1, DateTime.UtcNow));
        Assert.Equal(SnapshotValidity.Stale, stale3.Validity);
        Assert.Contains(stale3.StaleReasons, s => s.Contains("剩余空间"));
    }

    [Fact]
    public void Load_MissingSnapshot_And_LoadLatest_MissingVolume_AreInvalid()
    {
        var result = TestTrees.ScanSample(_root, withJunction: false);
        new SnapshotStore(DbPath).Save(result);

        Assert.Equal(SnapshotValidity.Invalid, new SnapshotStore(DbPath).Load(999, _root).Validity);
        Assert.Equal(SnapshotValidity.Invalid, new SnapshotStore(DbPath).LoadLatest("Q:\\").Validity);

        // 空库：任何卷都无快照
        var fresh = new SnapshotStore(Path.Combine(_dbDir, "fresh.db"));
        var freshLoad = fresh.LoadLatest(_root);
        Assert.Equal(SnapshotValidity.Invalid, freshLoad.Validity);
        Assert.Contains(freshLoad.InvalidReasons, s => s.Contains("没有已保存的快照"));
    }

    [Fact]
    public void LoadLatest_ReturnsNewest_OfTheVolume()
    {
        var store = new SnapshotStore(DbPath);
        var result = TestTrees.ScanSample(_root, withJunction: false);
        store.Save(result);
        store.Save(result);

        var load = store.LoadLatest(_root);
        Assert.Equal(SnapshotValidity.Valid, load.Validity);
        // 最新 = 第二次保存的 snapshot_id=2（同一秒内按 id 降序），RootPath 与原扫描一致
        Assert.Equal(result.RootPath, load.Result!.RootPath);
        Assert.Equal(result.TotalLogical, load.Result.TotalLogical);
    }

    [Fact]
    public void Load_HandlesParentDirIdGreaterThanChild()
    {
        // 增量快照的 dir_id 跨快照稳定，父目录 id 可能大于子目录；
        // 载入不能依赖 ORDER BY dir_id 的“父先于子”。
        var result = TestTrees.ScanSample(_root, withJunction: true);
        var store = new SnapshotStore(DbPath);
        store.Save(result);

        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE dirs SET dir_id = 999999
                WHERE snapshot_id = 1 AND parent_dir_id IS NULL;
                UPDATE dirs SET parent_dir_id = 999999
                WHERE snapshot_id = 1 AND parent_dir_id = 1;
                UPDATE top_files SET dir_id = 999999
                WHERE snapshot_id = 1 AND dir_id = 1;
                """;
            cmd.ExecuteNonQuery();
        }

        var load = store.Load(1, _root);
        Assert.Equal(SnapshotValidity.Valid, load.Validity);
        var r = load.Result!;
        Assert.Equal(result.TotalLogical, r.TotalLogical);
        Assert.NotEmpty(r.Root.Children);
        Assert.All(r.Root.Children, c => Assert.Same(r.Root, c.Parent));
    }

    [Fact]
    public void RoundTrip_UnicodeNames_AndDeepPaths()
    {
        // 深嵌套（20 层，避开 MAX_PATH）+ Unicode 名称
        var deep = _root;
        for (int i = 0; i < 20; i++) deep = Path.Combine(deep, $"层级{i}");
        Directory.CreateDirectory(deep);
        File.WriteAllBytes(Path.Combine(deep, "深处的文件.bin"), new byte[123]);
        File.WriteAllBytes(Path.Combine(_root, "中文名 文件.txt"), new byte[45]);

        var result = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10 });
        var store = new SnapshotStore(DbPath);
        store.Save(result);

        var load = store.Load(1, _root);
        Assert.Equal(SnapshotValidity.Valid, load.Validity);
        var r = load.Result!;
        Assert.Equal(result.TotalLogical, r.TotalLogical);

        var node = r.Root;
        for (int i = 0; i < 20; i++)
            node = node.Children.Single(c => c.Name == $"层级{i}");
        Assert.Equal(123, node.LogicalSize);
        Assert.NotNull(node.LargeFiles);
        Assert.Equal("深处的文件.bin", node.LargeFiles![0].Name);

        // TopFiles 包含中文文件且 FullPath 可还原
        var cnFile = r.TopFiles.Single(f => f.Name == "中文名 文件.txt");
        Assert.EndsWith("中文名 文件.txt", cnFile.FullPath);
    }
}
