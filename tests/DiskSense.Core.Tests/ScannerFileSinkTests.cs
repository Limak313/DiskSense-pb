using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>S2 验收：FileSink 逐文件流水 + 目录 mtime 采集；无 sink 时行为与基线一致。</summary>
public class ScannerFileSinkTests : IDisposable
{
    private readonly string _root;

    public ScannerFileSinkTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "disksense-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* 临时目录，清理失败不影响结果 */ }
    }

    private static void WriteFile(string path, int bytes)
        => File.WriteAllBytes(path, new byte[bytes]);

    [Fact]
    public void Scan_EmitsOneRecordPerFile_WithFieldsAndDirMapping()
    {
        // 布局: root\a.txt(25)  root\dirA\a1.txt(100)  root\dirA\sub\a2.txt(50)
        WriteFile(Path.Combine(_root, "a.txt"), 25);
        Directory.CreateDirectory(Path.Combine(_root, "dirA", "sub"));
        WriteFile(Path.Combine(_root, "dirA", "a1.txt"), 100);
        WriteFile(Path.Combine(_root, "dirA", "sub", "a2.txt"), 50);

        var sink = new CountingSink();
        var result = new Scanner().Scan(_root, new ScanOptions
        {
            LargeFileThresholdBytes = 10,
            FileSink = sink,
        });

        // 流水行数 == 文件数，字段与目录映射正确
        Assert.Equal(3, sink.Records.Count);
        var a1 = sink.Records.Single(r => r.Name == "a1.txt");
        Assert.Equal(100, a1.LogicalSize);
        Assert.Equal("dirA", a1.Dir.Name);
        Assert.False(a1.IsCloudPlaceholder);
        Assert.True(a1.ModifiedUtc > DateTime.UtcNow - TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Scan_Captures_DirModifiedUtc()
    {
        Directory.CreateDirectory(Path.Combine(_root, "dirA"));
        WriteFile(Path.Combine(_root, "dirA", "a1.txt"), 100);

        var result = new Scanner().Scan(_root);

        // 卷根与子目录的 mtime 都已采集（R6：仅展示/初筛用，不作正确性保证）
        Assert.NotNull(result.Root.ModifiedUtc);
        var dirA = result.Root.Children.Single(c => c.Name == "dirA");
        Assert.NotNull(dirA.ModifiedUtc);
        Assert.True(dirA.ModifiedUtc!.Value > DateTime.UtcNow - TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Scan_WithoutSink_BehavesAsBaseline()
    {
        WriteFile(Path.Combine(_root, "a.txt"), 25);
        Directory.CreateDirectory(Path.Combine(_root, "dirA"));
        WriteFile(Path.Combine(_root, "dirA", "a1.txt"), 100);

        // FileSink=null：零开销路径，统计与基线完全一致
        var result = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10 });

        Assert.Equal(125, result.TotalLogical);
        Assert.Equal(2, result.TotalFiles);
        Assert.Equal(1, result.TotalDirs);
        Assert.Equal(2, result.TopFiles.Count);
    }

    private sealed class CountingSink : IFileRecordSink
    {
        private readonly object _lock = new();
        public List<FileRecord> Records { get; } = new();

        public void Emit(in FileRecord record)
        {
            lock (_lock) Records.Add(record);
        }
    }
}
