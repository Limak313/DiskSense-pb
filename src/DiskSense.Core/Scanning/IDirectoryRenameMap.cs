namespace DiskSense.Core.Scanning;

/// <summary>
/// 目录改名映射（USN rename 配对产出；测试可注入）。基线子树按映射改路径复用，
/// 避免整棵子树重扫。实现必须保证旧路径未命中时返回 null。
/// </summary>
public interface IDirectoryRenameMap
{
    /// <summary>把基底旧路径重写为新路径；未命中返回 null。</summary>
    string? Remap(string path);

    /// <summary>这条旧路径是否为某次目录改名的顶层（其父链应改由新父目录重建）。</summary>
    bool IsRenameRoot(string path);

    /// <summary>可用的改名条数（诊断用）。</summary>
    int Count { get; }
}
