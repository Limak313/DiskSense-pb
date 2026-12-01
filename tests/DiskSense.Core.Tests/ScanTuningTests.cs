using DiskSense.Core.Models;
using DiskSense.Core.Scanning;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// B3 容差口径：默认值与夹取边界必须钉死——容差为 0 会重新引入跨源偏差假变更，
/// 过大则会把真实目录变更整片漏判。
/// </summary>
public class ScanTuningTests
{
    [Fact]
    public void Defaults_Are_50ms_And_ScanOptions_Uses_Them()
    {
        Assert.Equal(0.05, ScanTuning.DefaultMtimeToleranceSeconds, 9);
        Assert.Equal(ScanTuning.DefaultMtimeToleranceSeconds, new ScanOptions().MtimeToleranceSeconds, 9);
        Assert.Equal(0.01, ScanTuning.MinMtimeToleranceSeconds, 9);
        Assert.Equal(2.0, ScanTuning.MaxMtimeToleranceSeconds, 9);
    }

    [Theory]
    [InlineData(0.0, 0.01)]
    [InlineData(-1.0, 0.01)]
    [InlineData(0.009, 0.01)]
    [InlineData(0.01, 0.01)]
    [InlineData(0.05, 0.05)]
    [InlineData(2.0, 2.0)]
    [InlineData(2.001, 2.0)]
    [InlineData(99.0, 2.0)]
    public void Clamp_Keeps_Value_Inside_Range(double input, double expected)
        => Assert.Equal(expected, ScanTuning.ClampMtimeTolerance(input), 9);

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFinite_Values_Fall_Back_To_Default(double input)
        => Assert.Equal(ScanTuning.DefaultMtimeToleranceSeconds, ScanTuning.ClampMtimeTolerance(input), 9);

    [Theory]
    [InlineData(0.03, false, false, true)]  // 差异在容差内且未被重扫 → 被吸收的疑似偏差
    [InlineData(0.03, true, false, false)]  // 已被重扫（如 ACL 变化），不算吸收
    [InlineData(0.0, false, false, false)]  // 完全相等，不是偏差
    [InlineData(0.09, false, false, false)] // 超过 50ms 容差，是真变更
    [InlineData(0.03, false, true, false)]  // 基底缺 mtime，无法判定偏差
    public void IsAbsorbedSkew_Only_Counts_Zero_To_Tolerance(
        double deltaSeconds, bool rescanned, bool missingBase, bool expected)
    {
        var baseMtime = missingBase ? (DateTime?)null : DateTime.UtcNow;
        var current = baseline(baseMtime, deltaSeconds);
        Assert.Equal(expected,
            IncrementalScan.IsAbsorbedSkew(baseMtime, current, 0.05, rescanned));

        static DateTime? baseline(DateTime? b, double delta)
            => b is { } v ? v.AddSeconds(delta) : null;
    }
}
