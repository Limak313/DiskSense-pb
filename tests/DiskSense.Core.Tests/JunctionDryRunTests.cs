using DiskSense.Core.Rules;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// 干跑枚举不得穿透 junction（审查 P1-2）：junction 环曾导致无限下钻直到 PathTooLongException，
/// 把 clean/suggest 整个炸掉。
/// </summary>
public class JunctionDryRunTests : IDisposable
{
    private readonly string _root;

    public JunctionDryRunTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ds-loop-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private static bool MkLink(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
        });
        p!.WaitForExit(10_000);
        return p.ExitCode == 0;
    }

    [Fact]
    public void DryRun_With_SelfReferencing_Junction_Loop_Terminates()
    {
        // cache\a.bin + cache\loop → cache（自环）
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        File.WriteAllBytes(Path.Combine(cache, "a.bin"), new byte[10]);
        Assert.True(MkLink(Path.Combine(cache, "loop"), cache), "junction 创建失败");

        var rule = new CleanupRule
        {
            Id = "loop-test",
            Action = "delete-permanent",
            Targets = [new RuleTarget { Path = cache, Mode = "contents" }],
        };

        var eval = RuleEngine.Evaluate(rule, elevated: true); // 不得抛出/挂起

        // 环 junction 本身计 0 字节，真实文件只计一次
        Assert.Equal(10, eval.TotalBytes);
        Assert.Equal(1, eval.FileCount);
    }

    [Fact]
    public void DryRun_With_Nested_Junction_Loop_Terminates()
    {
        // cache\a.bin + cache\sub\b.bin + cache\sub\loop → cache（深一层回环）
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(Path.Combine(cache, "sub"));
        File.WriteAllBytes(Path.Combine(cache, "a.bin"), new byte[10]);
        File.WriteAllBytes(Path.Combine(cache, "sub", "b.bin"), new byte[20]);
        Assert.True(MkLink(Path.Combine(cache, "sub", "loop"), cache), "junction 创建失败");

        var rule = new CleanupRule
        {
            Id = "loop-test",
            Action = "delete-permanent",
            Targets = [new RuleTarget { Path = cache, Mode = "contents" }],
        };

        var eval = RuleEngine.Evaluate(rule, elevated: true);

        Assert.Equal(30, eval.TotalBytes); // a + b，loop 不穿透
        Assert.Equal(2, eval.FileCount);
    }
}
