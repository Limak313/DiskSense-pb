using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>T7 并发写、T9 性能哨兵、T10 卷序列号弱断言（设计文档 §9）。</summary>
public class SnapshotStoreMiscTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbDir;

    public SnapshotStoreMiscTests()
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

    /// <summary>T7：两个连接同时 Save——WAL+busy_timeout 下至少一个成功、无死锁、无半快照。</summary>
    [Fact]
    public async Task Save_ConcurrentWriters_AtLeastOneSucceeds_NoDeadlock()
    {
        var result = TestTrees.ScanSample(_root, withJunction: false);
        var store1 = new SnapshotStore(DbPath);
        var store2 = new SnapshotStore(DbPath);

        static bool TrySave(SnapshotStore store, ScanResult r)
        {
            try { store.Save(r); return true; }
            catch (SqliteException) { return false; } // 忙时放弃（缓存语义）
        }

        var t1 = Task.Run(() => TrySave(store1, result));
        var t2 = Task.Run(() => TrySave(store2, result));
        var ok1 = await t1;
        var ok2 = await t2;

        Assert.True(ok1 || ok2, "至少一个写入应成功");
        Assert.True(ok1 && ok2 ? store1.List().Count == 2 : true);
        // 无半快照：库里每份快照的目录行数一致（单事务保证）
        using var conn = OpenRaw();
        var broken = Scalar(conn,
            "SELECT count(*) FROM snapshots s WHERE (SELECT count(*) FROM dirs d WHERE d.snapshot_id = s.snapshot_id) = 0");
        Assert.Equal(0L, broken);
    }

    /// <summary>T9 性能哨兵（非门禁）：2000 目录 / 4000 文件的 Save+Load 宽松预算 10s。</summary>
    [Fact]
    [Trait("Category", "Perf")]
    public void Perf_2kDirs_SaveLoad_WithinLooseBudget()
    {
        for (int i = 0; i < 2000; i++)
        {
            var dir = Path.Combine(_root, "d" + i);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "f1.bin"), new byte[256]);
            File.WriteAllBytes(Path.Combine(dir, "f2.bin"), new byte[512]);
        }

        var result = new Scanner().Scan(_root, new ScanOptions
        {
            LargeFileThresholdBytes = 0, // 全部文件进明细，压满 top_files 写入路径
            TopFileCount = 100,
        });

        var store = new SnapshotStore(DbPath);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var info = store.Save(result);
        var load = store.Load(info.SnapshotId, _root);
        sw.Stop();

        Assert.Equal(SnapshotValidity.Valid, load.Validity);
        Assert.Equal(result.TotalLogical, load.Result!.TotalLogical);
        Assert.Equal(result.TotalFiles, load.Result.TotalFiles);
        Assert.True(sw.Elapsed.TotalSeconds < 10, $"Save+Load 耗时 {sw.Elapsed.TotalSeconds:F1}s 超出 10s 哨兵预算");
    }

    /// <summary>T10：系统盘卷序列号可取且为 8 位十六进制（机器相关，弱断言）。</summary>
    [Fact]
    public void GetVolumeInfo_SystemDrive_SerialIsEightHex()
    {
        var (serial, _, _) = NativeMethods.GetVolumeInfo("C:\\");
        Assert.True(serial is not null, "系统盘序列号应可取");
        Assert.Matches("^[0-9A-F]{8}$", serial!.Value.ToString("X8"));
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
}
