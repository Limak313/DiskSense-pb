using DiskSense.Core.Cleanup;
using DiskSense.Core.Classification;
using DiskSense.Core.Rules;
using DiskSense.Core.Safety;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// 安装包查找规则（mode: files + include + perFile）的干跑/执行/安全用例。
/// 沙箱规则用 delete-permanent，避免测试触碰回收站。
/// </summary>
public class InstallerFilesTests : IDisposable
{
    private readonly string _root;

    public InstallerFilesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ds-installer-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private CleanupRule SandboxRule(string relTarget, string mode = "files")
    {
        var target = Path.Combine(_root, relTarget);
        Directory.CreateDirectory(target);
        return new CleanupRule
        {
            Id = "installer-test",
            Title = "安装包测试规则",
            Action = "delete-permanent",
            PerFile = true,
            Targets = [new() { Path = target, Mode = mode }],
            Include = ["*.exe", "*.msi"],
        };
    }

    [Fact]
    public void Files_Mode_DryRun_Matches_Only_Included_Recursively()
    {
        var rule = SandboxRule("dl");
        File.WriteAllBytes(Path.Combine(_root, "dl", "setup.exe"), new byte[100]);
        File.WriteAllBytes(Path.Combine(_root, "dl", "notes.txt"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_root, "dl", "tool.zip"), new byte[10]);
        Directory.CreateDirectory(Path.Combine(_root, "dl", "软件", "nested"));
        File.WriteAllBytes(Path.Combine(_root, "dl", "软件", "nested", "app.msi"), new byte[50]);

        var ev = RuleEngine.Evaluate(rule, elevated: false);

        Assert.Empty(ev.SkippedReasons);
        Assert.Equal(150, ev.TotalBytes);           // 只统计 exe/msi，txt/zip 不计入
        Assert.Equal(2, ev.FileCount);
        Assert.Equal(2, ev.MatchedFiles.Count);     // PerFile=true 时收集逐文件明细
    }

    [Fact]
    public void Files_Mode_Without_PerFile_Does_Not_Collect_Details()
    {
        var rule = SandboxRule("dl");
        rule.PerFile = false;
        File.WriteAllBytes(Path.Combine(_root, "dl", "setup.exe"), new byte[30]);

        var ev = RuleEngine.Evaluate(rule, elevated: false);

        Assert.Equal(1, ev.FileCount);
        Assert.Empty(ev.MatchedFiles);
    }

    [Fact]
    public void OnlyPaths_Deletes_Selection_Only()
    {
        var rule = SandboxRule("dl");
        var a = Path.Combine(_root, "dl", "a.exe");
        var b = Path.Combine(_root, "dl", "b.exe");
        var c = Path.Combine(_root, "dl", "c.msi");
        File.WriteAllBytes(a, new byte[10]);
        File.WriteAllBytes(b, new byte[10]);
        File.WriteAllBytes(c, new byte[10]);

        var only = new HashSet<string>([a, c], StringComparer.OrdinalIgnoreCase);
        var report = CleanupExecutor.Execute(rule, forcePermanent: true, onlyPaths: only);

        Assert.Equal(0, report.FailCount);
        Assert.Equal(2, report.OkCount);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(c));
        Assert.True(File.Exists(b), "未勾选的文件被误删！");
    }

    [Fact]
    public void Unknown_Target_Mode_Is_Fail_Closed()
    {
        var dir = Path.Combine(_root, "bad");
        Directory.CreateDirectory(dir);
        var rulesDir = Path.Combine(_root, "rules-bad-mode");
        Directory.CreateDirectory(rulesDir);
        // 单引号 YAML 标量中反斜杠不需转义
        File.WriteAllText(Path.Combine(rulesDir, "bad.yaml"),
            $$"""
            - id: bad-mode
              title: 坏模式
              category: cautious
              action: delete-recycle
              targets:
                - { path: '{{dir}}', mode: whoope }
            """);

        var ex = Assert.Throws<InvalidDataException>(() => RuleEngine.LoadFromDirectory(rulesDir));
        Assert.Contains("mode", ex.Message);
    }

    [Fact]
    public void PerFile_With_NonDelete_Action_Is_Fail_Closed()
    {
        var rulesDir = Path.Combine(_root, "rules-bad-perfile");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "bad.yaml"),
            """
            - id: bad-perfile
              title: 坏 perFile
              category: cautious
              action: command
              command: 'echo hi'
              perFile: true
              targets: []
            """);

        Assert.Throws<InvalidDataException>(() => RuleEngine.LoadFromDirectory(rulesDir));
    }

    /// <summary>
    /// files 模式：递归枚举不穿透 junction/symlink（只删真实文件，链接目标一个不动）。
    /// 这是曾经存在、后来被误删的用例——执行侧必须有自己的回归，不能只靠干跑用例。
    /// </summary>
    [Fact]
    public void Files_Mode_Does_Not_Follow_Junction()
    {
        var rule = SandboxRule("dl");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "linked.exe"), new byte[10]);

        var link = Path.Combine(_root, "dl", "link");
        Assert.True(TestTrees.RunCmd($"mklink /J \"{link}\" \"{outside}\""), "junction 创建失败（测试环境应支持）");
        var real = Path.Combine(_root, "dl", "real.exe");
        File.WriteAllBytes(real, new byte[20]);

        // 干跑与执行必须同时看不到链接目标；否则干跑数字会骗人、执行会误删
        var ev = RuleEngine.Evaluate(rule, elevated: false);
        Assert.Equal(1, ev.FileCount);
        Assert.Equal(20, ev.TotalBytes);

        var report = CleanupExecutor.Execute(rule, forcePermanent: true);
        Assert.Equal(0, report.FailCount);
        Assert.Equal(1, report.OkCount);
        Assert.False(File.Exists(real));
        Assert.True(File.Exists(Path.Combine(outside, "linked.exe")), "junction 目标被穿透删除！");
    }

    /// <summary>
    /// 回归：files 模式锚点允许等于"用户收纳目录"（锚点只作枚举基准、自身永不被删），
    /// 但结构性高危路径（用户目录本体 / C:\Windows / 卷根）必须继续拒绝。
    /// 用例不依赖这些目录真实存在，也不做"取不到就跳过"的静默放行。
    /// </summary>
    [Fact]
    public void Files_Mode_May_Target_UserContentAnchors_But_Not_StructuralOnes()
    {
        var k = KnownPaths.Resolve();
        CleanupRule Rule(string target) => new()
        {
            Id = "anchor-test",
            Title = "锚点测试",
            Action = "delete-recycle",
            Targets = [new() { Path = target, Mode = "files" }],
            Include = ["*.exe"],
        };

        Guard.ValidateTarget(Rule(k.Downloads), k.Downloads, "files");      // 放行
        Guard.ValidateTarget(Rule(k.Desktop), k.Desktop, "files");          // 放行

        Assert.Throws<GuardException>(() => Guard.ValidateTarget(Rule(k.Downloads), k.Downloads, "contents"));
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(Rule(k.Downloads), k.Downloads, "whole"));

        Assert.Throws<GuardException>(() => Guard.ValidateTarget(Rule(k.UserProfile), k.UserProfile, "files"));
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(Rule(k.SystemRoot), k.SystemRoot, "files"));
    }

    /// <summary>files 规则必须用 include 收窄文件类型，空 include 等价于"锚点下全选"，加载即拒绝。</summary>
    [Fact]
    public void Files_Mode_Without_Include_Is_Fail_Closed()
    {
        var rulesDir = Path.Combine(_root, "rules-no-include");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "bad.yaml"),
            $$"""
            - id: no-include
              title: 无 include 的 files 规则
              category: cautious
              action: delete-recycle
              targets:
                - { path: '{{_root}}\dl', mode: files }
            """);

        var ex = Assert.Throws<InvalidDataException>(() => RuleEngine.LoadFromDirectory(rulesDir));
        Assert.Contains("include", ex.Message);
    }
}
