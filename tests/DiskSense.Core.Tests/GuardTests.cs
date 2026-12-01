using DiskSense.Core.Rules;
using DiskSense.Core.Safety;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// Guard 黄金用例：这些断言是本产品的安全底线，任何改动都不允许使其变红。
/// </summary>
public class GuardTests
{
    private static CleanupRule TempRule() => new()
    {
        Id = "user-temp",
        Targets = [new() { Path = "%LOCALAPPDATA%\\Temp", Mode = "contents" }],
    };

    private static CleanupRule WholeRule(string path) => new()
    {
        Id = "whole-test",
        Targets = [new() { Path = path, Mode = "whole" }],
    };

    // ---- 等值保护：一律拒绝 ----

    [Theory]
    [InlineData("C:\\")]
    [InlineData("C:\\Windows")]
    [InlineData("%SystemRoot%")]
    [InlineData("%USERPROFILE%")]
    [InlineData("%USERPROFILE%\\Desktop")]
    [InlineData("%USERPROFILE%\\Documents")]
    [InlineData("%LOCALAPPDATA%")]
    [InlineData("%APPDATA%")]
    [InlineData("%ProgramData%")]
    [InlineData("C:\\Program Files")]
    [InlineData("C:\\Program Files\\WindowsApps")]
    [InlineData("C:\\Users")]
    public void ValidateTarget_Rejects_ProtectedRoots(string target)
    {
        var rule = WholeRule(target);
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "whole"));
    }

    [Fact]
    public void ValidateTarget_Allows_RuleTarget()
    {
        var rule = TempRule();
        var full = Guard.ValidateTarget(rule, "%LOCALAPPDATA%\\Temp", "contents");
        Assert.EndsWith("Temp", full, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateTarget_Rejects_PathTraversal_Escaping()
    {
        var rule = TempRule();
        // %LOCALAPPDATA%\Temp\..\..\.. 归一后是 %LOCALAPPDATA% 本体 → 保护
        Assert.Throws<GuardException>(() =>
            Guard.ValidateTarget(rule, "%LOCALAPPDATA%\\Temp\\..\\..\\..", "contents"));
    }

    [Fact]
    public void ValidateTarget_Rejects_Wildcards_And_Relative()
    {
        var rule = TempRule();
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, "%LOCALAPPDATA%\\Te*", "contents"));
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, "Temp", "contents"));
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, "", "contents"));
    }

    [Fact]
    public void ValidateTarget_Rejects_Whole_Delete_Of_Reparse()
    {
        // 在用户目录下造一个 junction，whole 模式删除必须被拒
        var link = Path.Combine(Path.GetTempPath(), "ds-guard-junction-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(Path.GetTempPath(), "ds-guard-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        try
        {
            Assert.True(RunCmd($"mklink /J \"{link}\" \"{target}\""), "junction 创建失败");
            try
            {
                var rule = WholeRule(link);
                Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, link, "whole"));
            }
            finally
            {
                Directory.Delete(link, recursive: false);
            }
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }

    // ---- Windows 子树：白名单之外一律拒绝 ----

    [Theory]
    [InlineData("%SystemRoot%\\System32")]
    [InlineData("%SystemRoot%\\WinSxS")]
    [InlineData("%SystemRoot%\\Installer")]
    [InlineData("%SystemRoot%\\Fonts")]
    [InlineData("%SystemRoot%\\SysWOW64\\whatever")]
    public void ValidateTarget_Rejects_Windows_Subtree_Outside_Allowlist(string target)
    {
        var rule = WholeRule(target);
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "contents"));
    }

    [Theory]
    [InlineData("%SystemRoot%\\Temp")]
    [InlineData("%SystemRoot%\\Minidump")]
    [InlineData("%SystemRoot%\\SoftwareDistribution\\Download")]
    public void ValidateTarget_Allows_Windows_Subtree_Allowlist(string target)
    {
        var rule = WholeRule(target);
        Guard.ValidateTarget(rule, target, "contents"); // 不抛即通过
    }

    // ---- files 锚点：用户收纳目录放行，结构性高危路径等于即拒 ----

    private static CleanupRule FilesRule(string target) => new()
    {
        Id = "files-anchor",
        Targets = [new() { Path = target, Mode = "files" }],
        Include = ["*.exe"],
    };

    [Theory]
    [InlineData("C:\\")]
    [InlineData("%SystemRoot%")]
    [InlineData("%USERPROFILE%")]
    [InlineData("%LOCALAPPDATA%")]
    [InlineData("%APPDATA%")]
    [InlineData("%ProgramData%")]
    [InlineData("C:\\Program Files")]
    [InlineData("C:\\Program Files (x86)")]
    [InlineData("C:\\Program Files\\WindowsApps")]
    [InlineData("C:\\Users")]
    public void ValidateTarget_FilesMode_Rejects_StructuralAnchors(string target)
    {
        var rule = FilesRule(target);
        // files 的锚点只是枚举起点，但以结构性路径为锚点时，一条写宽的 include 就能横扫
        // 全盘 / 全用户目录 / 系统目录——因此必须与 contents/whole 一样等于即拒。
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "files"));
    }

    [Theory]
    [InlineData("%USERPROFILE%\\Downloads")]
    [InlineData("%USERPROFILE%\\Desktop")]
    [InlineData("%USERPROFILE%\\Documents")]
    [InlineData("%PUBLIC%\\Downloads")]
    public void ValidateTarget_FilesMode_Allows_UserContentAnchors(string target)
    {
        var rule = FilesRule(target);
        var full = Guard.ValidateTarget(rule, target, "files"); // 不抛：安装包规则正是以此类目录为锚点
        Assert.False(string.IsNullOrWhiteSpace(full));

        // 同一个锚点在 contents/whole 下仍须拒绝（锚点本身会被清空/删除/整目录删除）
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "contents"));
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "whole"));
    }

    [Fact]
    public void ValidateEntry_Rejects_Windows_Subtree_Even_If_Target_Is_Windows()
    {
        // 围栏兜底：即使上游把 files 锚点放宽成 C:\Windows（应当已被 ValidateTarget 拒），
        // 条目级也必须拦住 System32；而白名单内的 Temp 仍放行。
        var rule = FilesRule("%SystemRoot%");
        Assert.Throws<GuardException>(() => Guard.ValidateEntry(rule, @"C:\Windows\System32\kernel32.dll"));
        Assert.NotNull(Guard.ValidateEntry(rule, @"C:\Windows\Temp\setup.log"));
    }

    // ---- 条目围栏：必须严格位于规则 target 之内 ----

    [Fact]
    public void ValidateEntry_Allows_Inside_Target()
    {
        var rule = TempRule();
        var entry = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp", "somefile.tmp");
        var full = Guard.ValidateEntry(rule, entry);
        Assert.Equal(entry, full, ignoreCase: true);
    }

    [Fact]
    public void ValidateEntry_Rejects_Outside_Target()
    {
        var rule = TempRule();
        // Windows 下的文件：不在 target 内，且位于受保护子树
        Assert.Throws<GuardException>(() => Guard.ValidateEntry(rule, @"C:\Windows\notepad.exe"));
        // target 本身（等于 root，不是"严格低于"）
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        Assert.Throws<GuardException>(() => Guard.ValidateEntry(rule, root));
        // 用户桌面文件
        Assert.Throws<GuardException>(() => Guard.ValidateEntry(rule,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "简历.docx")));
    }

    [Fact]
    public void ValidateEntry_WorksWith_Wildcard_Target_Parent()
    {
        var rule = new CleanupRule
        {
            Id = "firefox-cache",
            Targets = [new() { Path = "%LOCALAPPDATA%\\Mozilla\\Firefox\\Profiles\\*\\cache2", Mode = "contents" }],
        };
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.NotNull(Guard.ValidateEntry(rule, Path.Combine(local, @"Mozilla\Firefox\Profiles\abc.default\cache2\x.css")));
        // 不在 Profiles\*\cache2 之下的条目拒绝
        Assert.Throws<GuardException>(() => Guard.ValidateEntry(rule, Path.Combine(local, @"Mozilla\Firefox\cache2\x.css")));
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
