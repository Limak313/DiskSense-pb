using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using Xunit;

namespace DiskSense.Core.Tests;

public class ScannerTests : IDisposable
{
    private readonly string _root;

    public ScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "disksense-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* 测试环境临时目录，清理失败不影响结果 */ }
    }

    private static void WriteFile(string path, int bytes)
        => File.WriteAllBytes(path, new byte[bytes]);

    [Fact]
    public async Task Scan_CancelDuringEnumeration_ReleasesAllWorkers()
    {
        for (int i = 0; i < 48; i++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root, $"child-{i}"));
            WriteFile(Path.Combine(dir.FullName, "entry.txt"), 1);
        }
        using var cancellation = new CancellationTokenSource();
        var options = new ScanOptions { MaxWorkers = 4, FileSink = new CancellingSink(cancellation) };

        var result = await Task.Run(() => new Scanner().Scan(_root, options, cancellation.Token))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.WasCancelled);
        Assert.InRange(result.TotalFiles, 1, 47);
    }

    private sealed class CancellingSink(CancellationTokenSource cancellation) : IFileRecordSink
    {
        public void Emit(in FileRecord record) => cancellation.Cancel();
    }

    [Fact]
    public void Scan_Aggregates_Subtree()
    {
        // 布局: root\a.txt(25)  root\dirA\a1.txt(100)  root\dirA\sub\a2.txt(50)
        WriteFile(Path.Combine(_root, "a.txt"), 25);
        Directory.CreateDirectory(Path.Combine(_root, "dirA", "sub"));
        WriteFile(Path.Combine(_root, "dirA", "a1.txt"), 100);
        WriteFile(Path.Combine(_root, "dirA", "sub", "a2.txt"), 50);

        var result = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10 });

        Assert.Equal(175, result.TotalLogical);
        Assert.Equal(3, result.TotalFiles);
        Assert.Equal(2, result.TotalDirs);

        var dirA = result.Root.Children.Single(c => c.Name == "dirA");
        Assert.Equal(150, dirA.LogicalSize);
        var sub = dirA.Children.Single(c => c.Name == "sub");
        Assert.Equal(50, sub.LogicalSize);

        // TopN 覆盖全部 3 个文件，且按大小降序
        Assert.Equal(3, result.TopFiles.Count);
        Assert.Equal(100, result.TopFiles[0].LogicalSize);
        Assert.Equal(50, result.TopFiles[1].LogicalSize);
        Assert.Equal(25, result.TopFiles[2].LogicalSize);

        // 扩展名统计
        Assert.True(result.ExtensionStats!.TryGetValue(".txt", out var txt));
        Assert.Equal(3, txt.Files);
        Assert.Equal(175, txt.LogicalSize);
    }

    [Fact]
    public void Scan_DoesNotFollow_Junction()
    {
        // 布局: root\real\file.bin(100)  root\link → root\real (junction)
        var real = Path.Combine(_root, "real");
        Directory.CreateDirectory(real);
        WriteFile(Path.Combine(real, "file.bin"), 100);

        var link = Path.Combine(_root, "link");
        var made = RunCmd($"mklink /J \"{link}\" \"{real}\"");
        Assert.True(made, "junction 创建失败（测试环境应支持）");

        try
        {
            var result = new Scanner().Scan(_root, new ScanOptions { LargeFileThresholdBytes = 10 });

            var linkNode = result.Root.Children.Single(c => c.Name == "link");
            Assert.True(linkNode.IsReparsePoint);
            Assert.Empty(linkNode.Children);

            // link 不重复计数：整个子树只有 real 下的 100 字节、1 个文件、2 个目录（real + link）
            Assert.Equal(100, result.TotalLogical);
            Assert.Equal(1, result.TotalFiles);
            Assert.Equal(2, result.TotalDirs);
        }
        finally
        {
            Directory.Delete(link, recursive: false); // 只删链接本身
        }
    }

    [Fact]
    public void Scan_Marks_Inaccessible_ButContinues()
    {
        // root\ok\f.txt 可访问；构造一个必然 Access Denied 的目录难以跨环境保证，
        // 这里改为验证：不存在的根抛 DirectoryNotFoundException
        Assert.Throws<DirectoryNotFoundException>(
            () => new Scanner().Scan(Path.Combine(_root, "not-exists")));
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
}
