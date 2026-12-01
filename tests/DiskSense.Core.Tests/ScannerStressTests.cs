using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// Scanner 并发压力测试（审查 P2-7）：深树 × 多 worker × 中途取消。
/// 核心不变量：任意节点 汇总 == 直接 + Σ子节点（取消后的部分树上同样成立）。
/// </summary>
public class ScannerStressTests : IDisposable
{
    private readonly string _root;

    public ScannerStressTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ds-stress-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    /// <summary>构树：depth 层、每层 breadth 个子目录、每目录 filesPerDir 个文件。</summary>
    private static (int Dirs, int Files) BuildTree(string root, int depth, int breadth, int filesPerDir, int fileSize)
    {
        int dirCount = 0, fileCount = 0;
        void Recurse(string dir, int level)
        {
            Directory.CreateDirectory(dir);
            dirCount++;
            for (int f = 0; f < filesPerDir; f++)
                File.WriteAllBytes(Path.Combine(dir, $"f{f}.bin"), new byte[fileSize]);
            fileCount += filesPerDir;
            if (level >= depth) return;
            for (int b = 0; b < breadth; b++)
                Recurse(Path.Combine(dir, $"d{b}"), level + 1);
        }
        Recurse(root, 0);
        return (dirCount, fileCount);
    }

    private static void VerifyAggregateInvariant(DirNode node)
    {
        long logical = node.DirectLogicalSize, files = node.DirectFileCount, dirs = 0;
        foreach (var c in node.Children)
        {
            logical += c.LogicalSize;
            files += c.FileCount;
            dirs += c.DirCount + 1;
        }
        Assert.Equal(node.LogicalSize, logical);
        Assert.Equal(node.FileCount, files);
        Assert.Equal(node.DirCount, dirs);

        foreach (var c in node.Children)
            VerifyAggregateInvariant(c);
    }

    [Fact]
    public void Stress_FullScan_Aggregates_Consistent_And_Accurate()
    {
        var (expectedDirs, expectedFiles) = BuildTree(_root, depth: 7, breadth: 3, filesPerDir: 1, fileSize: 7);
        Assert.Equal(3280, expectedDirs);   // Σ 3^k, k=0..7
        Assert.Equal(3280, expectedFiles);

        var result = new Scanner().Scan(_root, new ScanOptions
        {
            MaxWorkers = 16,
            LargeFileThresholdBytes = long.MaxValue, // 不保留明细，压力集中在遍历与聚合
        });

        Assert.Equal(expectedFiles, result.TotalFiles);
        Assert.Equal(expectedDirs - 1, result.TotalDirs); // 根不计入 DirCount
        Assert.Equal(expectedFiles * 7L, result.TotalLogical);
        Assert.Equal(0, result.InaccessibleCount);
        VerifyAggregateInvariant(result.Root);
    }

    [Fact]
    public async Task Stress_MidScan_Cancel_PartialTree_Still_Consistent()
    {
        BuildTree(_root, depth: 7, breadth: 3, filesPerDir: 1, fileSize: 7);

        // 多轮不同取消时点，命中不同的竞态窗口
        for (int round = 0; round < 4; round++)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(round * 9 + 4));
            ScanResult? partial = null;
            try
            {
                partial = new Scanner().Scan(_root, new ScanOptions { MaxWorkers = 16 }, cts.Token);
            }
            catch (OperationCanceledException)
            {
                continue; // 极早取消时可能直接抛出，也合法
            }

            // 已取消：标记 + 部分树聚合仍必须自洽
            if (partial.WasCancelled)
            {
                VerifyAggregateInvariant(partial.Root);
                Assert.True(partial.ScannedDirCount > 0 || partial.Root.Children.Count == 0);
            }
            else
            {
                // 完成得比取消窗口还快：数据必须完整正确
                Assert.Equal(3280, partial.TotalFiles);
                VerifyAggregateInvariant(partial.Root);
            }
            await Task.Yield(); // 保持 async 签名语义
        }
    }
}
