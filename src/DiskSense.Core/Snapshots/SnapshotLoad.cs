using System.Globalization;
using DiskSense.Core.Models;
using DiskSense.Core.Native;

namespace DiskSense.Core.Snapshots;

public enum SnapshotValidity
{
    /// <summary>与当前环境一致。</summary>
    Valid,

    /// <summary>可载入但可能过时（版本/时效/空间漂移），原因见 StaleReasons。</summary>
    Stale,

    /// <summary>不可载入（结构/卷身份不符），原因见 InvalidReasons，Result 为 null。</summary>
    Invalid,
}

/// <summary>
/// 载入结果。Invalid 时 Result 为 null 且 InvalidReasons 非空；
/// Stale 时 Result 可用但 StaleReasons 非空（调用方必须向用户展示过时原因）。
/// </summary>
public sealed record SnapshotLoad(
    SnapshotValidity Validity,
    IReadOnlyList<string> StaleReasons,
    IReadOnlyList<string> InvalidReasons,
    ScanResult? Result)
{
    public DateTime CreatedUtc { get; init; }
    public string? ScannerVersion { get; init; }
    public string? VolumeSerial { get; init; }
    public string? Kind { get; init; }
    public string? UsnMode { get; init; }

    public const string CompatWarning = "本次增量可能漏掉原地增长的文件";

    public string? CoverageWarning => Kind != "incremental" || UsnMode == "exact" ? null
        : UsnMode == "compat" ? CompatWarning : "增量模式未记录，可能漏掉原地增长的文件";
}

/// <summary>失效判定阈值（设计文档 §7）。</summary>
public sealed record SnapshotLoadPolicy
{
    public static readonly SnapshotLoadPolicy Default = new();

    /// <summary>快照最大年龄（天），超过记 stale。</summary>
    public double MaxAgeDays { get; init; } = 7;

    /// <summary>剩余空间漂移比例（相对总容量），超过记 stale。</summary>
    public double MaxFreeDriftRatio { get; init; } = 0.05;

    /// <summary>增量链深上限（full=0，每级增量 +1），达到记 stale。</summary>
    public int MaxIncrementalChainDepth { get; init; } = 5;

    /// <summary>增量链首（最近一次 full）最大年龄（天），超过记 stale。</summary>
    public double MaxIncrementalAgeDays { get; init; } = 14;
}

/// <summary>
/// 判定时的"当前世界状态"（扫描器版本 / 卷序列号 / 剩余空间 / 当前时间）。
/// Capture() 从真机取值；测试可注入伪造值隔离环境差异。
/// </summary>
public sealed record SnapshotContext(string ScannerVersion, string? VolumeSerial, long? FreeBytes, DateTime UtcNow)
{
    public static SnapshotContext Capture(string volumeRoot)
    {
        var (serial, _, _) = NativeMethods.GetVolumeInfo(volumeRoot);
        long? freeBytes = null;
        try
        {
            var drive = new DriveInfo(volumeRoot);
            if (drive.IsReady) freeBytes = drive.AvailableFreeSpace;
        }
        catch
        {
            // 可空字段，取不到就跳过该项判定
        }

        return new SnapshotContext(
            ScanSemantics.Current,
            serial is { } s ? s.ToString("X8", CultureInfo.InvariantCulture) : null,
            freeBytes,
            DateTime.UtcNow);
    }
}
