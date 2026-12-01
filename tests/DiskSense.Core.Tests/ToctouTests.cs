using DiskSense.Core.Cleanup;
using DiskSense.Core.Rules;
using DiskSense.Core.Safety;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// 删除前二次校验（TOCTOU 收紧）的黄金用例。
/// 原则：校验通过 → 真正删除之间，只要对象变成链接/父目录变成链接/不再位于规则围栏内，
/// 就必须按单项失败中止（GuardRejected），且不得触碰链接目标与围栏外内容。
/// </summary>
public class ToctouTests : IDisposable
{
    private readonly string _root;

    public ToctouTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ds-toctou-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private CleanupRule Rule(string relTarget, string mode = "contents") => new()
    {
        Id = "toctou-test",
        Title = "TOCTOU 测试规则",
        Action = "delete-permanent",
        Targets = [new() { Path = Path.Combine(_root, relTarget), Mode = mode }],
    };

    [Fact]
    public void Symlinked_File_Inside_Target_Is_Rejected_And_Link_Target_Survives()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var precious = Path.Combine(outside, "precious.txt");
        File.WriteAllText(precious, "must survive");

        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        var link = Path.Combine(cache, "innocent.log");

        try { File.CreateSymbolicLink(link, precious); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // 该机未开启开发者模式/无符号链接权限，构造不出攻击面
        }

        var report = CleanupExecutor.Execute(Rule("cache"), forcePermanent: true);

        Assert.Equal(1, report.FailCount);
        Assert.Equal(0, report.OkCount);
        var item = Assert.Single(report.Items);
        Assert.False(item.Ok);
        Assert.Equal(CleanupFailureKind.GuardRejected, item.FailureKind);
        Assert.Contains("链接", item.Error);
        Assert.True(File.Exists(precious), "符号链接指向的文件被误删！");
        Assert.True(File.Exists(link), "链接存根本身不应被删除");
    }

    [Fact]
    public void File_Target_Under_Junction_Parent_Is_Rejected()
    {
        // 规则 target 写的是 root\link\target.txt，link 是 junction → outside。
        // 删除该路径会穿透到围栏外，必须在父目录这一层拦住。
        var outside = Path.Combine(_root, "outside2");
        Directory.CreateDirectory(outside);
        var victim = Path.Combine(outside, "victim.txt");
        File.WriteAllText(victim, "outside content");

        var link = Path.Combine(_root, "link");
        Assert.True(RunCmd($"mklink /J \"{link}\" \"{outside}\""), "junction 创建失败");
        try
        {
            var rule = Rule(@"link\victim.txt", mode: "file");
            var report = CleanupExecutor.Execute(rule, forcePermanent: true);

            Assert.Equal(1, report.FailCount);
            var item = Assert.Single(report.Items);
            Assert.Equal(CleanupFailureKind.GuardRejected, item.FailureKind);
            Assert.Contains("父目录", item.Error);
            Assert.True(File.Exists(victim), "经 junction 的删除穿透到了规则围栏外！");
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link, recursive: false);
        }
    }

    [Fact]
    public void Normal_File_Still_Deletes_After_Recheck()
    {
        // 对照组：二次校验不得误伤正常条目
        var cache = Path.Combine(_root, "normal");
        Directory.CreateDirectory(cache);
        var f = Path.Combine(cache, "plain.tmp");
        File.WriteAllBytes(f, new byte[12]);

        var report = CleanupExecutor.Execute(Rule("normal"), forcePermanent: true);

        Assert.Equal(0, report.FailCount);
        Assert.Equal(1, report.OkCount);
        Assert.False(File.Exists(f));
    }

    [Theory]
    [InlineData(@"\\server\share\dir")]
    [InlineData(@"\\?\UNC\server\share\dir")]
    [InlineData(@"\\.\PhysicalDrive0")]
    public void Network_And_Device_Targets_Are_Rejected_By_Guard(string target)
    {
        var rule = new CleanupRule { Id = "t", Targets = [new RuleTarget { Path = target, Mode = "contents" }] };
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "contents"));
    }

    [Theory]
    [InlineData(@"\\server\share\dir\file.tmp")]
    [InlineData(@"\\?\UNC\server\share\dir\file.tmp")]
    public void Network_Entry_Paths_Are_Rejected_By_Guard(string entry)
    {
        var rule = new CleanupRule { Id = "t", Targets = [new RuleTarget { Path = @"C:\Temp", Mode = "contents" }] };
        Assert.Throws<GuardException>(() => Guard.ValidateEntry(rule, entry));
    }

    [Theory]
    [InlineData(@"..\..\Windows\System32")]
    [InlineData(@"C:\Temp\..\Windows\System32")]
    public void DotDot_Escape_Is_Resolved_Then_Rejected(string target)
    {
        var rule = new CleanupRule { Id = "t", Targets = [new RuleTarget { Path = target, Mode = "contents" }] };
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "contents"));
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
