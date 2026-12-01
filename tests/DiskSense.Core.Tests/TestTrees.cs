using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>扫描快照测试共用的临时树构造。</summary>
public static class TestTrees
{
    public static bool RunCmd(string arguments)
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

    /// <summary>junction 先单独删链接本身，再递归删树；清理失败静默（临时目录，不影响结果）。</summary>
    public static void TryDeleteTree(string path)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path))
            {
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                    File.Delete(dir); // junction：只删链接本身，不递归目标
            }
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 临时目录，清理失败不影响结果
        }
    }

    /// <summary>
    /// 布局: root\a.txt(25)  root\dirA\a1.txt(100)  root\dirA\sub\a2.txt(50)  [root\link → dirA (junction)]
    /// </summary>
    public static ScanResult ScanSample(string root, bool withJunction, ScanOptions? options = null)
    {
        File.WriteAllBytes(Path.Combine(root, "a.txt"), new byte[25]);
        Directory.CreateDirectory(Path.Combine(root, "dirA", "sub"));
        File.WriteAllBytes(Path.Combine(root, "dirA", "a1.txt"), new byte[100]);
        File.WriteAllBytes(Path.Combine(root, "dirA", "sub", "a2.txt"), new byte[50]);

        if (withJunction)
        {
            var link = Path.Combine(root, "link");
            Assert.True(RunCmd($"mklink /J \"{link}\" \"{Path.Combine(root, "dirA")}\""),
                "junction 创建失败（测试环境应支持）");
        }

        options ??= new ScanOptions { LargeFileThresholdBytes = 10 };
        return new Scanner().Scan(root, options);
    }
}
