using DiskSense.Core.Utils;
using Xunit;

namespace DiskSense.Core.Tests;

public class PathExTests
{
    [Theory]
    [InlineData(@"C:\a\b", @"\\?\C:\a\b")]
    [InlineData(@"\\server\share\x", @"\\?\UNC\server\share\x")]
    [InlineData(@"\\?\C:\already", @"\\?\C:\already")]
    public void ToExtendedPath_AddsPrefix(string input, string expected)
        => Assert.Equal(expected, PathEx.ToExtendedPath(input));

    [Theory]
    [InlineData(@"\\?\C:\a\b", @"C:\a\b")]
    [InlineData(@"\\?\UNC\server\share", @"\\server\share")]
    [InlineData(@"C:\plain", @"C:\plain")]
    public void ToDisplayPath_StripsPrefix(string input, string expected)
        => Assert.Equal(expected, PathEx.ToDisplayPath(input));

    [Theory]
    [InlineData(@"C:\a\b\", @"C:\a\b")]
    [InlineData(@"C:\a\b", @"C:\a\b")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@".\x", "x")] // 相对当前目录解析后以 x 结尾
    public void Normalize_TrimsTrailingSeparator(string input, string endsWith)
        => Assert.EndsWith(endsWith.Replace(".\\", ""), PathEx.Normalize(input));

    [Fact]
    public void IsUnderOrEqual_Basic()
    {
        Assert.True(PathEx.IsUnderOrEqual(@"C:\Users\alice", @"C:\Users"));
        Assert.True(PathEx.IsUnderOrEqual(@"C:\Users", @"C:\Users"));          // 相等
        Assert.True(PathEx.IsUnderOrEqual(@"C:\Users\alice", @"C:\users"));    // 大小写
        Assert.True(PathEx.IsUnderOrEqual(@"C:\Windows", @"C:\"));             // 卷根
        Assert.False(PathEx.IsUnderOrEqual(@"C:\Program Files", @"C:\Users")); // 兄弟
        Assert.False(PathEx.IsUnderOrEqual(@"C:\UserX", @"C:\User"));          // 部分同名目录
        Assert.False(PathEx.IsUnderOrEqual(@"C:\Users", @"C:\Users\alice"));   // 反向
        Assert.False(PathEx.IsUnderOrEqual(@"D:\Users", @"C:\"));              // 不同卷
    }

    [Fact]
    public void IsUnderOrEqual_LongPathPrefix_Equivalent()
    {
        Assert.True(PathEx.IsUnderOrEqual(@"\\?\C:\a\b", @"C:\a"));
        Assert.True(PathEx.IsUnderOrEqual(@"C:\a\b", @"\\?\C:\a"));
    }
}
