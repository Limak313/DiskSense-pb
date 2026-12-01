namespace DiskSense.Core.Models;

/// <summary>
/// 目录树节点。直接统计（Direct*）在扫描期间由负责该目录的工作线程写入；
/// 子树统计（LogicalSize 等）由扫描结束后的聚合趟填充。
/// </summary>
public sealed class DirNode
{
    /// <summary>目录名；卷根为空字符串。</summary>
    public required string Name { get; init; }

    /// <summary>展示用路径（不带 \\?\ 前缀）。</summary>
    public required string Path { get; init; }

    public DirNode? Parent { get; internal set; }

    public List<DirNode> Children { get; } = new();

    /// <summary>本目录直属的“大文件”（≥ LargeFileThresholdBytes），用于 TopN 与按需下钻。</summary>
    public List<FileItem>? LargeFiles { get; internal set; }

    // ---- 直接统计（单写者，扫描期写入） ----
    public long DirectLogicalSize { get; internal set; }
    public long DirectAllocatedSize { get; internal set; }
    public long DirectFileCount { get; internal set; }
    public long DirectDirCount { get; internal set; }

    // ---- 子树聚合（扫描后一次填充） ----
    public long LogicalSize { get; internal set; }
    public long AllocatedSize { get; internal set; }
    public long FileCount { get; internal set; }
    /// <summary>子树内目录数（不含自身）。</summary>
    public long DirCount { get; internal set; }

    /// <summary>本节点自身是 junction/symlink 存根（未穿透过，大小计 0）。</summary>
    public bool IsReparsePoint { get; internal set; }

    /// <summary>枚举时遭遇 Access Denied / IO 错误，统计可能不完整。</summary>
    public bool IsInaccessible { get; internal set; }

    /// <summary>子树内含 OneDrive 等云占位符文件（清理候选必须排除）。</summary>
    public bool HasCloudPlaceholders { get; internal set; }

    /// <summary>
    /// 目录自身的 mtime（枚举时采集，卷根可能为 null）。
    /// 注意：目录 mtime 不传播孙辈变化（R6），仅作展示与 v2 增量初筛，不作正确性保证。
    /// </summary>
    public DateTime? ModifiedUtc { get; internal set; }

    public bool IsVolumeRoot => Parent is null;

    /// <summary>子树聚合后的逻辑大小，格式化展示。</summary>
    public string SizeText => Utils.SizeFormat.Human(AllocatedSize);
}
