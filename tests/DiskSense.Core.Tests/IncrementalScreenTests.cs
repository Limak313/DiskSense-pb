using DiskSense.Core.Scanning;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// 增量初筛决策表（T-Inc19 的可测内核）。
///
/// 为什么要有这组用例：真实"存在但读不了"的目录难以在测试里稳定构造
/// （deny RD/RA 只能让枚举失败，mtime 仍可读），所以把判定抽成纯函数钉死语义。
/// 其中"基值不可访问必须恒重扫"是最容易退化的一条：一旦按 mtime 复用、
/// 或把 stat 失败当成"已删除"跳过，该目录就会从新树里彻底消失，而父目录的
/// direct_dirs 还带着它——增量与全量当场不等价。
/// </summary>
public class IncrementalScreenTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const double Tol = 0.05; // 与 ScanOptions.MtimeToleranceSeconds 默认值一致（50ms）

    /// <summary>
    /// 默认容差必须是 50ms：2026-11-14 实测基底（父目录枚举清单）与初筛（直读 stat）对刚创建目录
    /// 差 10.2~10.5ms，10ms 容差下 1001 目录里 147 个被误判变更。这条用例防止有人把默认值改回 10ms。
    /// </summary>
    [Fact]
    public void Default_Tolerance_CoversCrossSourceSkew()
    {
        Assert.Equal(0.05, new DiskSense.Core.Models.ScanOptions().MtimeToleranceSeconds);

        // 实测偏差落在容差内 → 复用，不重扫
        var d = IncrementalScan.ScreenBaseDir(false, T0, T0.AddMilliseconds(10.4), Tol);
        Assert.False(d.Rescan);
        Assert.False(IncrementalScan.ShouldEnumerate(d));

        // 超过容差 → 仍要重扫，容差放宽容不等于放弃变更检测
        var far = IncrementalScan.ScreenBaseDir(false, T0, T0.AddMilliseconds(60), Tol);
        Assert.True(far.Rescan);
        Assert.True(IncrementalScan.ShouldEnumerate(far));
    }

    [Fact]
    public void Inaccessible_BaseDir_IsAlwaysRescanned_EvenWhenStatFails()
    {
        var d = IncrementalScan.ScreenBaseDir(
            baseInaccessible: true, baseMtime: T0, currentMtime: null, toleranceSeconds: Tol);

        Assert.True(d.Rescan);
        Assert.True(d.Inaccessible);
        Assert.False(d.Exists);
        // 修复前这里返回 false：不可访问目录既不重扫也不复用 → 整棵子树消失
        Assert.True(IncrementalScan.ShouldEnumerate(d));
    }

    [Fact]
    public void Inaccessible_BaseDir_IsRescanned_EvenWhenMtimeUnchanged()
    {
        // ACL 变化不改变 mtime：按 mtime 复用的旧实现会永久沿用"还能读"的旧视角
        var d = IncrementalScan.ScreenBaseDir(true, T0, T0, Tol);

        Assert.True(d.Rescan);
        Assert.True(IncrementalScan.ShouldEnumerate(d));
    }

    [Fact]
    public void Inaccessible_BaseDir_UsesCurrentMtime_WhenItIsReadable()
    {
        var m = T0.AddSeconds(3);
        var d = IncrementalScan.ScreenBaseDir(true, T0, m, Tol);

        Assert.True(d.Rescan);
        Assert.True(d.Exists);   // stat 成功说明路径仍在，只是枚举被拒
        Assert.True(d.Inaccessible);
    }

    [Fact]
    public void AccessibleDir_WithFailedStat_IsNotEnqueued()
    {
        // 真被删掉的目录不需要重扫：父目录 mtime 必变，重枚举时自然消失
        var d = IncrementalScan.ScreenBaseDir(false, T0, null, Tol);

        Assert.True(d.Rescan);
        Assert.False(d.Exists);
        Assert.False(d.Inaccessible);
        Assert.False(IncrementalScan.ShouldEnumerate(d));
    }

    [Fact]
    public void Unchanged_Dir_IsReused_NotEnqueued()
    {
        var d = IncrementalScan.ScreenBaseDir(false, T0, T0.AddMilliseconds(1), Tol); // 1ms 在容差内

        Assert.False(d.Rescan);
        Assert.True(d.Exists);
        Assert.False(IncrementalScan.ShouldEnumerate(d));
    }

    [Fact]
    public void Changed_Dir_IsRescanned()
    {
        var d = IncrementalScan.ScreenBaseDir(false, T0, T0.AddSeconds(5), Tol);

        Assert.True(d.Rescan);
        Assert.True(IncrementalScan.ShouldEnumerate(d));
    }

    [Fact]
    public void Dir_WithoutBaseMtime_IsRescanned()
    {
        // 基底没有 mtime（旧库或首次采集失败）时不能判定"未变"，必须重扫
        var d = IncrementalScan.ScreenBaseDir(false, null, T0, Tol);

        Assert.True(d.Rescan);
        Assert.True(IncrementalScan.ShouldEnumerate(d));
    }
}
