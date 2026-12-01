using DiskSense.Core.Rules;
using DiskSense.Core.Safety;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// Guard 防别名黄金用例（审查 P1-1）：8.3 短名、尾随点/空格。
/// 这些断言是安全底线，任何改动都不允许使其变红。
/// </summary>
public class GuardAliasTests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    private static string? TryGetShortPath(string longPath)
    {
        var sb = new StringBuilder(1024);
        uint len = GetShortPathNameW(longPath, sb, (uint)sb.Capacity);
        if (len == 0 || len >= (uint)sb.Capacity) return null;
        var s = sb.ToString();
        return s.Contains('~') ? s : null; // 卷可能禁用 8.3 名
    }

    private static CleanupRule TempRule() => new()
    {
        Id = "user-temp",
        Targets = [new RuleTarget { Path = "%LOCALAPPDATA%\\Temp", Mode = "contents" }],
    };

    [Fact]
    public void ShortName_Of_ProtectedFolder_Is_Rejected()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var shortPath = TryGetShortPath(documents);
        if (shortPath is null)
            return; // 卷禁用 8.3 名时无从构造攻击面

        var rule = new CleanupRule { Id = "t", Targets = [new RuleTarget { Path = shortPath, Mode = "contents" }] };
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, shortPath, "contents"));
    }

    [Fact]
    public void ShortName_Of_RuleTarget_Resolves_To_LongPath()
    {
        var temp = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        var shortPath = TryGetShortPath(temp);
        if (shortPath is null)
            return;

        var rule = TempRule();
        var full = Guard.ValidateTarget(rule, shortPath, "contents");
        Assert.EndsWith("Temp", full, StringComparison.OrdinalIgnoreCase); // 解析回长名
        Assert.DoesNotContain("~", full);
    }

    [Theory]
    [InlineData("%USERPROFILE%\\Documents.")]
    [InlineData("%USERPROFILE%\\Documents. ")]
    [InlineData("%USERPROFILE%\\Documents .")]
    public void Trailing_Dots_And_Spaces_Resolve_To_Protected_Root(string target)
    {
        var rule = new CleanupRule { Id = "t", Targets = [new RuleTarget { Path = target, Mode = "contents" }] };
        Assert.Throws<GuardException>(() => Guard.ValidateTarget(rule, target, "contents"));
    }

    [Fact]
    public void Trailing_Dots_On_RuleTarget_Accepted()
    {
        var rule = TempRule();
        Guard.ValidateTarget(rule, "%LOCALAPPDATA%\\Temp.", "contents"); // 不抛即通过
    }

    [Fact]
    public void Mixed_Case_Windows_Temp_Still_Allowed()
    {
        var rule = new CleanupRule { Id = "t", Targets = [new RuleTarget { Path = "%SystemRoot%\\Temp", Mode = "contents" }] };
        Guard.ValidateTarget(rule, "c:\\WiNdOwS\\temp", "contents"); // 不抛即通过
    }
}
