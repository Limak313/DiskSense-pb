namespace DiskSense.Core.Models;

/// <summary>
/// 增量重扫的可调参数与取值范围（唯一口径）。GUI 设置、CLI 参数、ScanOptions 默认值
/// 都必须经这里夹取，避免"设置了但没生效"或出现 0 容差这种必然误判的配置。
/// </summary>
public static class ScanTuning
{
    /// <summary>容差下限：10ms。低于此值会重新引入"父目录清单 vs 直接 stat"的跨源偏差假变更。</summary>
    public const double MinMtimeToleranceSeconds = 0.01;

    /// <summary>容差上限：2s。再大就会把真实变更（新建目录后立刻写入）成片漏判。</summary>
    public const double MaxMtimeToleranceSeconds = 2.0;

    /// <summary>默认 50ms：覆盖实测 10.2~10.5ms 的跨源偏差，又不至于漏掉正常目录变更。</summary>
    public const double DefaultMtimeToleranceSeconds = 0.05;

    /// <summary>夹取到 [10ms, 2s]；NaN/无穷回默认值。</summary>
    public static double ClampMtimeTolerance(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            return DefaultMtimeToleranceSeconds;
        return Math.Clamp(seconds, MinMtimeToleranceSeconds, MaxMtimeToleranceSeconds);
    }
}
