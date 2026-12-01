using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

public sealed class SnapshotComparisonTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("disksense-compare-").FullName;
    private string Root => Path.Combine(_temp, "scan");
    private string Db => Path.Combine(_temp, "snapshots.db");

    public void Dispose() => TestTrees.TryDeleteTree(_temp);

    [Fact]
    public void Compare_OrdersByTimeAndRanksNestedGrowth_AndSupportsDrillDown()
    {
        Write(@"grow\nested\one.bin", 1);
        Write(@"removed\old.bin", 131072);
        Write(@"steady\same.bin", 1);
        var store = new SnapshotStore(Db);
        var before = store.Save(new Scanner().Scan(Root));
        File.Delete(Path.Combine(Root, "removed", "old.bin"));
        Directory.Delete(Path.Combine(Root, "removed"));
        Write(@"grow\nested\one.bin", 2097152);
        Write(@"added\new.bin", 65536);
        var after = store.Save(new Scanner().Scan(Root));

        var comparison = store.Compare(after.SnapshotId, before.SnapshotId, Root);
        var rootFrame = comparison.BuildFrame();
        Assert.Equal(before.SnapshotId, comparison.BeforeId);
        Assert.Equal(after.SnapshotId, comparison.AfterId);
        Assert.Equal(3, rootFrame.GrowthCount);
        Assert.Equal(1, rootFrame.ShrinkCount);
        Assert.Equal("grow", rootFrame.Changes[0].Key);
        Assert.Equal(@"grow\nested", rootFrame.Changes[1].Key);
        Assert.Null(rootFrame.Changes.Single(row => row.Key == "added").BeforeBytes);
        Assert.Null(rootFrame.Changes.Single(row => row.Key == "removed").AfterBytes);
        Assert.Equal("", comparison.BuildFrame("grow").ParentKey);

        var nested = comparison.BuildFrame(@"grow\nested");
        Assert.Equal("grow", nested.ParentKey);
        Assert.True(nested.Scope.Delta > 0);
        Assert.Empty(nested.Changes);
    }

    [Fact]
    public void Compare_RejectsDifferentScanSemantics()
    {
        Write("one.bin", 1);
        var store = new SnapshotStore(Db);
        var snapshot = new Scanner().Scan(Root);
        var before = store.Save(snapshot);
        var after = store.Save(snapshot);
        using var conn = new SqliteConnection($"Data Source={Db}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE snapshots SET scanner_version = 'scan.2' WHERE snapshot_id = $id";
        cmd.Parameters.AddWithValue("$id", before.SnapshotId);
        cmd.ExecuteNonQuery();

        var error = Assert.Throws<InvalidOperationException>(() => store.Compare(before.SnapshotId, after.SnapshotId, Root));
        Assert.Contains("扫描口径不同", error.Message);
    }

    [Fact]
    public void Compare_MarksStaleSnapshotAndPersistedCompatCoverage()
    {
        Write(@"work\one.bin", 1);
        var store = new SnapshotStore(Db);
        var records = new List<FileRecord>();
        var options = new ScanOptions { FileSink = new FileRecordBuffer(records) };
        var before = store.Save(new Scanner().Scan(Root, options), options, records);
        var incremental = store.TryIncrementalRescanDetailed(Root, options).Result;
        Assert.NotNull(incremental);
        var after = store.Load(incremental.Info.SnapshotId, Root);
        Assert.Equal("compat", after.UsnMode);
        Assert.Equal(SnapshotLoad.CompatWarning, after.CoverageWarning);

        using var conn = new SqliteConnection($"Data Source={Db}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE snapshots SET created_utc = '2020-01-01T00:00:00.0000000Z', inaccessible_count = 1 WHERE snapshot_id = $id";
        cmd.Parameters.AddWithValue("$id", before.SnapshotId);
        cmd.ExecuteNonQuery();

        var comparison = store.Compare(before.SnapshotId, incremental.Info.SnapshotId, Root);
        Assert.Contains(comparison.Warnings, warning => warning.Contains("天未更新") && warning.Contains("部分不可访问"));
        Assert.Contains(comparison.Warnings, warning => warning.Contains(SnapshotLoad.CompatWarning));
    }

    private void Write(string relativePath, int length)
    {
        var path = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
    }
}
