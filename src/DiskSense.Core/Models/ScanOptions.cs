namespace DiskSense.Core.Models;

public sealed class ScanOptions
{
    /// <summary>并行工作线程数。</summary>
    public int MaxWorkers { get; set; } = Math.Clamp(Environment.ProcessorCount, 1, 16);

    /// <summary>保留明细的大文件阈值（字节）。调小会显著增加内存占用。</summary>
    public long LargeFileThresholdBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>TopN 大文件数量。</summary>
    public int TopFileCount { get; set; } = 100;

    /// <summary>是否统计按扩展名汇总（全局）。</summary>
    public bool KeepExtensionStats { get; set; } = true;

    /// <summary>
    /// 增量重扫的目录 mtime 比较容差（秒）。基底快照的目录 mtime 取自父目录枚举清单，
    /// 增量初筛用 <see cref="System.IO.Directory.GetLastWriteTimeUtc"/> 直读，两者对刚创建/刚写入的
    /// 目录实测可差 10.2~10.5ms（2026-11-14 实测：1001 目录里 147 个被误判变更），故默认放到 50ms。
    /// 代价：容差内的真实变更会漏判一次，由下一次全量/后续增量纠正；目录级变更间隔远大于此。
    /// 允许范围与夹取逻辑见 <see cref="ScanTuning"/>（<see cref="DiskSense.Core.Scanning.IncrementalScan"/> 也会再夹一次）。
    /// </summary>
    public double MtimeToleranceSeconds { get; set; } = ScanTuning.DefaultMtimeToleranceSeconds;

    /// <summary>
    /// 扫描期间逐文件流出通道（默认 null = 零开销路径）。
    /// 实现须自行保证线程安全：Emit 会被多个工作线程并发调用。
    /// </summary>
    public IFileRecordSink? FileSink { get; set; }
}

/// <summary>扫描文件流水出口（--ledger / v2 增量对账用）。</summary>
public interface IFileRecordSink
{
    void Emit(in FileRecord record);
}

/// <summary>单个文件的枚举记录。Dir 为所属目录节点（实现侧映射 dir_id），节点对象在扫描期间稳定。</summary>
public readonly record struct FileRecord(
    DirNode Dir,
    string Name,
    long LogicalSize,
    long AllocatedSize,
    DateTime ModifiedUtc,
    FileAttributes Attributes,
    bool IsCloudPlaceholder);
