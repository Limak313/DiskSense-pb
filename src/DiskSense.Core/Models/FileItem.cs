namespace DiskSense.Core.Models;

/// <summary>扫描保留明细的文件（默认仅 ≥ 阈值的大文件）。</summary>
public sealed class FileItem
{
    public required string Name { get; init; }
    public required DirNode Parent { get; init; }
    public long LogicalSize { get; init; }
    public long AllocatedSize { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public System.IO.FileAttributes Attributes { get; init; }

    /// <summary>OneDrive 等云占位符：内容不在本地，绝不可列入清理候选。</summary>
    public bool IsCloudPlaceholder { get; init; }

    public string FullPath =>
        Parent.Path.EndsWith('\\') ? Parent.Path + Name : Parent.Path + "\\" + Name;
}
