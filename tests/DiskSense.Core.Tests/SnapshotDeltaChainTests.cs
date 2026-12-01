using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>B2 快照文件差异链：黄金等价、压实、链断裂回退、增长控制。</summary>
public class SnapshotDeltaChainTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbDir;
    private string DbPath => Path.Combine(_dbDir, "snapshots.db");

    public SnapshotDeltaChainTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "disksense-b2-" + Guid.NewGuid().ToString("N"));
        _dbDir = Path.Combine(Path.GetTempPath(), "disksense-b2-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_dbDir);
    }

    public void Dispose()
    {
        TestTrees.TryDeleteTree(_root);
        TestTrees.TryDeleteTree(_dbDir);
    }

    private (ScanResult Result, List<FileRecord> Records) Scan()
    {
        var records = new List<FileRecord>();
        var options = new ScanOptions { LargeFileThresholdBytes = 64 << 20, FileSink = new FileRecordBuffer(records) };
        var result = new Scanner().Scan(_root, options);
        Assert.Equal(result.TotalFiles, records.Count);
        return (result, records);
    }

    private static void BuildTree(string root, int dirs = 3, int filesPerDir = 30)
    {
        for (var d = 0; d < dirs; d++)
        {
            var dir = Path.Combine(root, "d" + d);
            Directory.CreateDirectory(dir);
            for (var f = 0; f < filesPerDir; f++)
                File.WriteAllBytes(Path.Combine(dir, $"f{f:D3}.txt"), new byte[10 + f]);
        }
    }

    private static HashSet<(string Path, long Size, long Alloc, int Cloud, string? Ext)> Effective(
        SnapshotStore store, long sid)
    {
        var set = new HashSet<(string, long, long, int, string?)>();
        foreach (var r in store.ReadEffectiveFileRecords(sid))
            set.Add((r.DirPath.TrimEnd('\\') + "\\" + r.Name, r.LogicalSize, r.AllocatedSize,
                r.IsCloudPlaceholder ? 1 : 0, r.Ext));
        return set;
    }

    private static long RawStoredRows(string dbPath, long sid)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM file_records WHERE snapshot_id=$id";
        cmd.Parameters.AddWithValue("$id", sid);
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public void DeltaChain_GoldenEquivalent_ToFreshFullSnapshot()
    {
        BuildTree(_root);
        var store = new SnapshotStore(DbPath);
        var (result1, records1) = Scan();
        var info1 = store.Save(result1, ledgerRecords: records1);
        Assert.Null(info1.ParentSnapshotId);
        Assert.Equal(0, info1.DeltaDepth);

        // 改 6 / 删 3 / 增 4：父快照只写差异行
        for (var f = 0; f < 6; f++)
            File.WriteAllBytes(Path.Combine(_root, "d0", $"f{f:D3}.txt"), new byte[500 + f]);
        for (var f = 6; f < 9; f++)
            File.Delete(Path.Combine(_root, "d0", $"f{f:D3}.txt"));
        for (var n = 0; n < 4; n++)
            File.WriteAllBytes(Path.Combine(_root, "d1", $"new{n}.txt"), new byte[60 + n]);

        var (result2, records2) = Scan();
        var info2 = store.Save(result2, ledgerRecords: records2);
        Assert.Equal(1L, info2.ParentSnapshotId);
        Assert.Equal(1, info2.DeltaDepth);
        Assert.True(info2.FileRecordRows < records2.Count,
            $"差异行 {info2.FileRecordRows} 应小于全量 {records2.Count}");

        var freshDb = Path.Combine(_dbDir, "fresh.db");
        var fresh = new SnapshotStore(freshDb);
        var (freshResult, freshRecords) = Scan();
        fresh.Save(freshResult, ledgerRecords: freshRecords);

        var effective = Effective(store, info2.SnapshotId);
        var full = Effective(fresh, 1);
        Assert.Equal(full, effective);
        Assert.Equal(freshResult.TotalLogical, result2.TotalLogical);
        Assert.Equal(freshResult.TotalFiles, result2.TotalFiles);

        // 再走一层；合并结果仍须与现场全量逐字段一致
        File.WriteAllBytes(Path.Combine(_root, "d2", "f000.txt"), new byte[777]);
        File.Delete(Path.Combine(_root, "d1", "new0.txt"));
        var (result3, records3) = Scan();
        var info3 = store.Save(result3, ledgerRecords: records3);
        Assert.Equal(info2.SnapshotId, info3.ParentSnapshotId);
        Assert.Equal(2, info3.DeltaDepth);
        Assert.Equal(Effective(new SnapshotStore(freshDb), 1), effective); // 旧对照组未被改写

        var fresh2 = new SnapshotStore(Path.Combine(_dbDir, "fresh2.db"));
        var (fr4, fr4Rec) = Scan();
        fresh2.Save(fr4, ledgerRecords: fr4Rec);
        Assert.Equal(Effective(fresh2, 1), Effective(store, info3.SnapshotId));
    }

    [Fact]
    public void DeltaRows_AreBoundedByChangedFiles_WhenChainHasRoom()
    {
        BuildTree(_root, dirs: 4, filesPerDir: 250); // 1000 文件
        var store = new SnapshotStore(DbPath);
        var (r1, rec1) = Scan();
        store.Save(r1, ledgerRecords: rec1);

        for (var round = 0; round < 2; round++)
        {
            for (var d = 0; d < 4; d++)
            for (var i = 0; i < 25; i++)
            {
                var f = round * 25 + i;
                File.WriteAllBytes(Path.Combine(_root, $"d{d}", $"f{f:D3}.txt"), new byte[800 + f]);
            }
            var (r, rec) = Scan();
            var info = store.Save(r, ledgerRecords: rec);
            Assert.Equal(1 + round, info.DeltaDepth);
            Assert.InRange(info.FileRecordRows, 90, 140); // 100 改动 + 少量增删补偿
        }
    }

    [Fact]
    public void FullSave_Compacts_WhenDeltaChainReachesLimit()
    {
        BuildTree(_root, dirs: 2, filesPerDir: 5);
        var store = new SnapshotStore(DbPath);
        var info = new List<SnapshotSaveInfo>();
        for (var i = 0; i < SnapshotStore.MaxDeltaDepth + 2; i++)
        {
            var (r, rec) = Scan();
            info.Add(store.Save(r, ledgerRecords: rec));
        }

        Assert.Null(info[0].ParentSnapshotId);
        for (var i = 1; i <= SnapshotStore.MaxDeltaDepth; i++)
        {
            Assert.Equal(info[i - 1].SnapshotId, info[i].ParentSnapshotId);
            Assert.Equal(i, info[i].DeltaDepth);
        }
        Assert.Null(info[^1].ParentSnapshotId); // 超限 → 压实全量
        Assert.Equal(0, info[^1].DeltaDepth);
    }

    [Fact]
    public void ChainBreak_LoadStillShowsTree_ButIncrementalFallsBackFull()
    {
        BuildTree(_root, dirs: 2, filesPerDir: 8);
        var store = new SnapshotStore(DbPath);
        var (r1, rec1) = Scan();
        store.Save(r1, ledgerRecords: rec1);
        var (r2, rec2) = Scan();
        var second = store.Save(r2, ledgerRecords: rec2);
        var (r3, rec3) = Scan();
        var third = store.Save(r3, ledgerRecords: rec3);
        Assert.Equal(second.SnapshotId, third.ParentSnapshotId);

        // 手动删父：子快照树仍可载入，但标记流水链断裂
        Assert.True(store.Delete(second.SnapshotId));
        var load = store.Load(third.SnapshotId, _root);
        Assert.NotNull(load.Result);
        Assert.Contains(load.StaleReasons, s => s.Contains("差异链断裂", StringComparison.Ordinal));

        // 资格闸必须拒绝拿断裂链做增量基底，回退全量
        var attempt = store.TryIncrementalRescanDetailed(_root);
        Assert.Null(attempt.Result);
        Assert.Equal(SnapshotStore.IncrementalFallbackReason.IncompleteFileRecords, attempt.FallbackReason);

        // 下一次保存自动修复：接不上父 → 落全量
        var (r4, rec4) = Scan();
        var repaired = store.Save(r4, ledgerRecords: rec4);
        Assert.Null(repaired.ParentSnapshotId);
        Assert.Equal(rec4.Count, RawStoredRows(DbPath, repaired.SnapshotId));
    }

    [Fact]
    public void Prune_RetainsAncestorsNeededByDeltaChain()
    {
        BuildTree(_root, dirs: 2, filesPerDir: 5);
        var store = new SnapshotStore(DbPath);
        var ids = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            var (r, rec) = Scan();
            ids.Add(store.Save(r, ledgerRecords: rec).SnapshotId);
        }

        // 只留 1 份也不能把链首删掉：最新 → 父 → 祖父
        var pruned = store.Prune(_root, keep: 1);
        Assert.DoesNotContain(ids[1], pruned);
        Assert.DoesNotContain(ids[2], pruned);
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM snapshots WHERE snapshot_id IN ($a,$b,$c)";
        cmd.Parameters.AddWithValue("$a", ids[0]);
        cmd.Parameters.AddWithValue("$b", ids[1]);
        cmd.Parameters.AddWithValue("$c", ids[2]);
        Assert.Equal(3L, (long)cmd.ExecuteScalar()!);
    }
}
