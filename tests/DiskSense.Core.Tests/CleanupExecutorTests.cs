using DiskSense.Core.Cleanup;
using DiskSense.Core.Rules;
using Xunit;

namespace DiskSense.Core.Tests;

public class CleanupExecutorTests : IDisposable
{
    private readonly string _root;

    public CleanupExecutorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ds-cleanup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private CleanupRule SandboxRule(string relTarget, string mode = "contents") => new()
    {
        Id = "sandbox-test",
        Title = "沙箱测试规则",
        Action = "delete-permanent",
        Targets = [new() { Path = Path.Combine(_root, relTarget), Mode = mode }],
    };

    [Fact]
    public void Contents_Mode_Deletes_Children_Keeps_Root()
    {
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(Path.Combine(cache, "nested", "deep"));
        File.WriteAllBytes(Path.Combine(cache, "a.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(cache, "nested", "b.bin"), new byte[50]);
        File.WriteAllBytes(Path.Combine(cache, "nested", "deep", "c.bin"), new byte[25]);

        var report = CleanupExecutor.Execute(SandboxRule("cache"), forcePermanent: true);

        Assert.Equal(0, report.FailCount);
        // 直接子项 2 个：a.bin 文件 + nested 目录（含其全部子树）
        Assert.Equal(2, report.OkCount);
        Assert.Equal(175, report.BytesDeleted);
        Assert.True(Directory.Exists(cache));       // 根目录保留
        Assert.Empty(Directory.GetFileSystemEntries(cache)); // 内容清空
    }

    [Fact]
    public void Exclude_Pattern_Is_Honored()
    {
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        File.WriteAllBytes(Path.Combine(cache, "keep.lock"), new byte[10]);
        File.WriteAllBytes(Path.Combine(cache, "drop.tmp"), new byte[10]);

        var rule = SandboxRule("cache");
        rule.Exclude.Add("*.lock");
        var report = CleanupExecutor.Execute(rule, forcePermanent: true);

        Assert.True(File.Exists(Path.Combine(cache, "keep.lock")));
        Assert.False(File.Exists(Path.Combine(cache, "drop.tmp")));
    }

    [Fact]
    public void Whole_Mode_Deletes_Directory()
    {
        var dir = Path.Combine(_root, "whole-target");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "sub", "f.bin"), new byte[10]);

        var report = CleanupExecutor.Execute(SandboxRule("whole-target", mode: "whole"), forcePermanent: true);

        Assert.Equal(0, report.FailCount);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Junction_Inside_Target_Is_Not_Followed()
    {
        // cache\link → sandbox\precious；清理 cache 不得伤及 precious。
        // 收紧 TOCTOU 后策略是「不删链接本身」：链接存根留原地，按 GuardRejected 单项失败记账。
        var precious = Path.Combine(_root, "precious");
        Directory.CreateDirectory(precious);
        var preciousFile = Path.Combine(precious, "keep.txt");
        File.WriteAllBytes(preciousFile, new byte[10]);

        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        var link = Path.Combine(cache, "link");
        Assert.True(RunCmd($"mklink /J \"{link}\" \"{precious}\""), "junction 创建失败");
        try
        {
            var report = CleanupExecutor.Execute(SandboxRule("cache"), forcePermanent: true);

            Assert.Equal(1, report.FailCount);
            Assert.Equal(0, report.OkCount);
            var item = Assert.Single(report.Items);
            Assert.Equal(CleanupFailureKind.GuardRejected, item.FailureKind);
            Assert.True(File.Exists(preciousFile), "junction 目标内容被误删！");
            Assert.True(Directory.Exists(link), "链接存根本身也不应被删除（策略：宁可留着）");
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link, recursive: false);
        }
    }

    [Fact]
    public void Recycle_Sends_File_To_Recycle_Bin()
    {
        // 单个小文件走回收站路径（验证 SHFileOperation 封装），文件留在回收站中不影响系统
        var dir = Path.Combine(_root, "recycle");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "to-bin.txt");
        File.WriteAllBytes(file, new byte[7]);

        var rule = SandboxRule("recycle"); // delete-permanent
        rule.Action = "delete-recycle";
        var report = CleanupExecutor.Execute(rule);

        Assert.Equal(0, report.FailCount);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Locked_File_Fails_Individually_Without_Aborting()
    {
        var dir = Path.Combine(_root, "locked");
        Directory.CreateDirectory(dir);
        var locked = Path.Combine(dir, "locked.log");
        File.WriteAllBytes(locked, new byte[10]);

        using var handle = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None); // 独占占用

        var report = CleanupExecutor.Execute(SandboxRule("locked"), forcePermanent: true);

        Assert.Equal(1, report.FailCount);
        Assert.Equal(0, report.OkCount);
        Assert.True(File.Exists(locked));
        Assert.Contains(report.Items, i => i.Error is not null);
    }

    /// <summary>
    /// 回收站路径下，单文件被独占占用 → SHFileOperation 返回 0x20（2026-11-14 受控实测）。
    /// 这条用例钉住"失败归为被占用"，而不是把原始错误码当唯一解释丢给用户。
    /// 注：会给测试机的回收站增加一个几字节的废弃文件。
    /// </summary>
    [Fact]
    public void Recycle_Locked_File_Is_Classified_As_InUse()
    {
        var dir = Path.Combine(_root, "recycle-locked");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "busy.log");
        File.WriteAllBytes(file, new byte[10]);

        using var handle = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);

        var rule = SandboxRule("recycle-locked");
        rule.Action = "delete-recycle";
        var report = CleanupExecutor.Execute(rule);

        Assert.Equal(1, report.FailCount);
        var item = Assert.Single(report.Items);
        Assert.False(item.Ok);
        Assert.Equal(CleanupFailureKind.InUse, item.FailureKind);
        Assert.Contains("占用", item.Error);
        Assert.Contains("0x00000020", item.Error);
        Assert.True(File.Exists(file));
    }

    /// <summary>
    /// 目录里有子项被占用 → 整目录无法移入回收站时返回 0x7C。
    /// 这解释了实测中 1.7GB Temp 目录"整目录失败"的真实原因：不是太大或路径太深，
    /// 而是当时仍有子文件被 VS 安装器占用。
    /// </summary>
    [Fact]
    public void Recycle_Directory_With_Locked_Child_Is_Classified_As_InUseDirectory()
    {
        var dir = Path.Combine(_root, "recycle-dir");
        Directory.CreateDirectory(Path.Combine(dir, "payload"));
        File.WriteAllBytes(Path.Combine(dir, "payload", "small.bin"), new byte[10]);
        var locked = Path.Combine(dir, "payload", "busy.cab");
        File.WriteAllBytes(locked, new byte[10]);

        using var handle = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var rule = SandboxRule("recycle-dir", mode: "whole");
        rule.Action = "delete-recycle";
        var report = CleanupExecutor.Execute(rule);

        Assert.Equal(1, report.FailCount);
        var item = Assert.Single(report.Items);
        Assert.Equal(CleanupFailureKind.InUseDirectory, item.FailureKind);
        Assert.Contains("0x0000007C", item.Error);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void Failure_Summary_Groups_InUse_And_Skips_Empty_Categories()
    {
        var items = new List<CleanupItemResult>
        {
            new() { Path = @"C:\Temp\a.log", Ok = false, FailureKind = CleanupFailureKind.InUse },
            new() { Path = @"C:\Temp\dir", Ok = false, FailureKind = CleanupFailureKind.InUseDirectory },
            new() { Path = @"C:\Temp\b.tmp", Ok = false, FailureKind = CleanupFailureKind.NoPermission },
            new() { Path = @"C:\Temp\c.tmp", Ok = true },
        };

        Assert.Equal("被占用 2 项 / 无权限 1 项", CleanupFailure.Summary(items));
        Assert.Equal(CleanupFailure.Describe(CleanupFailureKind.InUseDirectory), CleanupFailure.TopHint(items));
        Assert.Null(CleanupFailure.Summary(items.Where(i => i.Ok)));
        Assert.Null(CleanupFailure.TopHint(new List<CleanupItemResult>()));
    }

    /// <summary>
    /// 重试入口只重跑「上次失败的路径」：contents 模式下 onlyPaths 必须把没失败过的兄弟项留下，
    /// 否则一次重试会顺带删掉第一次清理时还不存在、后来才出现的文件。
    /// </summary>
    [Fact]
    public void Contents_Mode_With_OnlyPaths_Deletes_Only_Given_Children()
    {
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        var keep = Path.Combine(cache, "new-after-failure.bin");
        var retry = Path.Combine(cache, "failed-earlier.bin");
        File.WriteAllBytes(keep, new byte[40]);
        File.WriteAllBytes(retry, new byte[10]);

        var report = CleanupExecutor.Execute(SandboxRule("cache"), forcePermanent: true,
            onlyPaths: new HashSet<string>([retry], StringComparer.OrdinalIgnoreCase));

        Assert.Equal(1, report.OkCount);
        Assert.Equal(0, report.FailCount);
        Assert.Equal(10, report.BytesDeleted);
        Assert.False(File.Exists(retry));
        Assert.True(File.Exists(keep), "只重试失败项时误删了未被重试的同级文件");
    }

    [Theory]
    [InlineData("contents")]
    [InlineData("files")]
    public void Confirmed_Paths_Exclude_New_Files_And_Respect_Rule_Filters(string mode)
    {
        var cache = Path.Combine(_root, "cache");
        var directory = mode == "files" ? Path.Combine(cache, "nested") : cache;
        Directory.CreateDirectory(directory);
        var approved = Path.Combine(directory, "approved.tmp");
        var keep = Path.Combine(directory, "keep.tmp");
        var ignored = Path.Combine(directory, "other.log");
        var newFile = Path.Combine(directory, "new.tmp");
        foreach (var path in new[] { approved, keep, ignored }) File.WriteAllText(path, "data");

        var rule = SandboxRule("cache", mode);
        rule.Include.Add("*.tmp");
        rule.Exclude.Add("keep*");
        var preview = CleanupExecutor.Preview(rule);
        Assert.Equal(new CleanupPreviewEntry(approved, false), Assert.Single(preview.Entries));
        Assert.True(File.Exists(approved));

        File.WriteAllText(newFile, "created after preview");
        var onlyPaths = preview.Entries.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        var report = CleanupExecutor.Execute(rule, onlyPaths: onlyPaths);

        Assert.Equal(1, report.OkCount);
        Assert.False(File.Exists(approved));
        Assert.True(File.Exists(keep));
        Assert.True(File.Exists(ignored));
        Assert.True(File.Exists(newFile));
    }

    [Fact]
    public void Whole_Target_Preview_Lists_The_Directory_And_Does_Not_Include_New_Matches()
    {
        var approved = Path.Combine(_root, "cache-approved");
        var newDirectory = Path.Combine(_root, "cache-new");
        Directory.CreateDirectory(approved);
        File.WriteAllText(Path.Combine(approved, "child.bin"), "data");
        var rule = SandboxRule("cache-*", "whole");

        var preview = CleanupExecutor.Preview(rule);
        Assert.Equal(new CleanupPreviewEntry(approved, true), Assert.Single(preview.Entries));
        Directory.CreateDirectory(newDirectory);

        var report = CleanupExecutor.Execute(rule, onlyPaths: new HashSet<string>([approved], StringComparer.Ordinal));

        Assert.Equal(1, report.OkCount);
        Assert.False(Directory.Exists(approved));
        Assert.True(Directory.Exists(newDirectory));
    }

    [Fact]
    public void File_Target_Preview_Lists_Only_Selected_Files()
    {
        var path = Path.Combine(_root, "approved.bin");
        var other = Path.Combine(_root, "other.bin");
        File.WriteAllText(path, "data");
        File.WriteAllText(other, "data");
        var rule = SandboxRule("approved.bin", "file");
        rule.Targets.Add(new RuleTarget { Path = other, Mode = "file" });
        var selected = new HashSet<string>([path], StringComparer.OrdinalIgnoreCase);

        var preview = CleanupExecutor.Preview(rule, selected);

        Assert.Equal(new CleanupPreviewEntry(path, false), Assert.Single(preview.Entries));
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(other));
    }

    [Theory]
    [InlineData(0x20, CleanupFailureKind.InUse)]
    [InlineData(0x7C, CleanupFailureKind.InUseDirectory)]
    [InlineData(0x78, CleanupFailureKind.NoPermission)]
    [InlineData(0x2, CleanupFailureKind.NotFound)]
    public void Classify_Maps_Observed_Shell_Codes(int code, CleanupFailureKind expected)
        => Assert.Equal(expected, CleanupFailure.Classify(code));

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
