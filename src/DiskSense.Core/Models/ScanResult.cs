namespace DiskSense.Core.Models;

/// <summary>按扩展名聚合的文件数与逻辑大小。</summary>
public sealed record ExtensionStat(long Files, long LogicalSize);

public sealed class ScanResult
{
    public required string RootPath { get; init; }        // 展示路径
    public required DirNode Root { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public required int Workers { get; init; }
    public required uint ClusterSize { get; init; }
    public required IReadOnlyList<FileItem> TopFiles { get; init; }
    public Dictionary<string, ExtensionStat>? ExtensionStats { get; init; }

    public long ScannedDirCount { get; init; }
    public long InaccessibleCount { get; init; }
    public long ReparseCount { get; init; }
    public long CloudFileCount { get; init; }
    public bool WasCancelled { get; init; }

    public long TotalLogical => Root.LogicalSize;
    public long TotalAllocated => Root.AllocatedSize;
    public long TotalFiles => Root.FileCount;
    public long TotalDirs => Root.DirCount;
}
