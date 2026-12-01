using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// 扫描语义版本（snapshots.scanner_version）。
///
/// 体检时的 bug：版本取自 Core 程序集版本，而仓库没设 &lt;Version&gt;，所以恒为 1.0.0——
/// 增量资格闸第 3 道门永远放行，哪怕扫描口径已经变了。
/// 这组用例把"语义版本必须独立于程序集版本"钉住，避免有人图省事再改回程序集版本。
/// </summary>
public class ScanSemanticsTests
{
    [Fact]
    public void Version_IsDecoupledFromAssemblyVersion()
    {
        var assemblyVersion = typeof(SnapshotStore).Assembly.GetName().Version?.ToString(3);

        Assert.NotEqual(assemblyVersion, ScanSemantics.Current);
        Assert.StartsWith("scan.", ScanSemantics.Current);
    }

    [Fact]
    public void Version_IsStable_AndMatchesDeclaredConstant()
    {
        // 递增就改这里：改动会让旧快照在 Load 记 stale、增量资格闸拒绝，属于有意为之的破坏性变更
        Assert.Equal("scan.4", ScanSemantics.Current);
        Assert.Equal(4, ScanSemantics.Version);
    }

    [Fact]
    public void SavedSnapshot_RecordsCurrentSemanticVersion()
    {
        var root = Path.Combine(Path.GetTempPath(), "disksense-tests-" + Guid.NewGuid().ToString("N"));
        var dbDir = Path.Combine(Path.GetTempPath(), "disksense-tests-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(dbDir);
        try
        {
            File.WriteAllBytes(Path.Combine(root, "a.txt"), new byte[10]);
            var store = new SnapshotStore(Path.Combine(dbDir, "snapshots.db"));
            store.Save(new Scanner().Scan(root));
            Assert.Equal(ScanSemantics.Current, store.List().Single().ScannerVersion);
        }
        finally
        {
            TestTrees.TryDeleteTree(root);
            TestTrees.TryDeleteTree(dbDir);
        }
    }
}
