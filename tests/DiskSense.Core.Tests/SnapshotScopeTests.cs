using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

public sealed class SnapshotScopeTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("disksense-scope-").FullName;
    private string Db => Path.Combine(_work, "snapshots.db");
    private string ScanDirectory => Path.Combine(_work, "scan");

    public void Dispose() => TestTrees.TryDeleteTree(_work);

    [Fact]
    public void ScanInput_NormalizesDriveAliases_WithoutResolvingThemAgainstWorkingDirectory()
    {
        Directory.CreateDirectory(ScanDirectory);
        var root = Path.GetPathRoot(ScanDirectory)!;
        var drive = root.TrimEnd('\\');
        var before = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = ScanDirectory;
            Assert.Equal(root, ScanRoot.Normalize(drive));
            Assert.Equal(root, ScanRoot.Normalize(drive.ToLowerInvariant() + "/"));
            Assert.Equal(root, ScanRoot.Normalize(@"\\?\" + root));
            Assert.Null(ScanRoot.StoredPath(drive));
            Assert.Throws<ArgumentException>(() => ScanRoot.Normalize(drive + "scan"));
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }
    }

    [Fact]
    public void LegacyDriveRelativeSnapshot_IsListedButExcludedFromLatestBaseAndComparison()
    {
        var store = new SnapshotStore(Db);
        var (scan, records) = Scan();
        var verified = store.Save(scan, ledgerRecords: records);
        var ambiguous = store.Save(scan, ledgerRecords: records);
        var root = Path.GetPathRoot(ScanDirectory)!;
        var drive = root.TrimEnd('\\');
        RewritePaths(verified.SnapshotId, root, root);
        RewritePaths(ambiguous.SnapshotId, drive, drive);

        Assert.Equal(2, store.List().Count);
        Assert.Null(store.List().Single(row => row.SnapshotId == ambiguous.SnapshotId).Scope);
        Assert.Equal(verified.SnapshotId, store.GetLatestSnapshotId(drive));
        Assert.Equal(verified.SnapshotId, store.GetLatestIncrementalBase(root)?.SnapshotId);
        Assert.Equal(SnapshotValidity.Invalid, store.Load(ambiguous.SnapshotId, root).Validity);
        var error = Assert.Throws<InvalidOperationException>(() =>
            store.Compare(verified.SnapshotId, ambiguous.SnapshotId, root));
        Assert.Contains("扫描范围未核验", error.Message);
    }

    [Fact]
    public void DisagreeingTreeRoot_IsExcludedFromReuseAndDedupe()
    {
        var store = new SnapshotStore(Db);
        var (scan, records) = Scan();
        var legacy = store.Save(scan, ledgerRecords: records);
        RewritePaths(legacy.SnapshotId, ScanDirectory, _work);

        Assert.Null(store.GetLatestSnapshotId(ScanDirectory));
        Assert.Null(store.ProbeIncrementalBase(ScanDirectory, out var reason));
        Assert.Equal(SnapshotStore.IncrementalFallbackReason.UnverifiedScanScope, reason);

        var fresh = store.Save(scan, ledgerRecords: records, policy: new SnapshotSavePolicy(SnapshotDedupePolicy.Auto));
        Assert.False(fresh.Deduped);
        Assert.Null(fresh.ParentSnapshotId);
        Assert.Equal(fresh.SnapshotId, store.GetLatestSnapshotId(ScanDirectory));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("NOT-THIS-VOLUME")]
    public void UnknownOrDifferentSerial_CannotFeedIncrementalOrDeltaChain(string? serial)
    {
        var store = new SnapshotStore(Db);
        var (scan, records) = Scan();
        var legacy = store.Save(scan, ledgerRecords: records);
        Exec("UPDATE snapshots SET serial_number = $serial WHERE snapshot_id = $id;",
            ("$serial", (object?)serial ?? DBNull.Value), ("$id", legacy.SnapshotId));
        Assert.Null(store.GetLatestSnapshotId(ScanDirectory));
        Assert.Null(store.ProbeIncrementalBase(ScanDirectory, out var reason));
        Assert.Equal(SnapshotStore.IncrementalFallbackReason.VolumeIdentityChanged, reason);

        var fresh = store.Save(scan, ledgerRecords: records, policy: new SnapshotSavePolicy(SnapshotDedupePolicy.Auto));
        Assert.False(fresh.Deduped);
        Assert.Null(fresh.ParentSnapshotId);
        Assert.Throws<InvalidOperationException>(() => store.Compare(legacy.SnapshotId, fresh.SnapshotId, ScanDirectory));
    }

    private (ScanResult Result, List<FileRecord> Records) Scan()
    {
        Directory.CreateDirectory(ScanDirectory);
        File.WriteAllText(Path.Combine(ScanDirectory, "sample.txt"), "fixture");
        var records = new List<FileRecord>();
        return (new Scanner().Scan(ScanDirectory, new ScanOptions { FileSink = new FileRecordBuffer(records) }), records);
    }

    private void RewritePaths(long id, string snapshotRoot, string treeRoot)
        => Exec("""
            UPDATE snapshots SET root_path = $snapshotRoot WHERE snapshot_id = $id;
            UPDATE dirs SET path = $treeRoot WHERE snapshot_id = $id AND parent_dir_id IS NULL;
            """, ("$id", id), ("$snapshotRoot", snapshotRoot), ("$treeRoot", treeRoot));

    private void Exec(string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = new SqliteConnection($"Data Source={Db};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }
}
