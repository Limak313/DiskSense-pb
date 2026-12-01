using DiskSense.Core.Classification;
using DiskSense.Core.Models;

namespace DiskSense.Core.Visualization;

/// <summary>
/// 空间地图（treemap）的一个色块。面积权重是 <see cref="Bytes"/>（占用大小），
/// <see cref="Fraction"/> 是相对当前焦点目录的占比（0~1）。
/// </summary>
public sealed record TreemapCell(
    string Path,
    string Name,
    long Bytes,
    double Fraction,
    FileCategory Category,
    string CategoryLabel,
    bool HasChildren,
    string Flags,
    int MergedCount,
    long FileCount,
    long DirCount)
{
    /// <summary>长尾聚合块（「其他 N 个目录」），不可下钻。</summary>
    public bool IsAggregate => MergedCount > 0;

    /// <summary>只有还有子目录的真实目录块才允许点击下钻。</summary>
    public bool CanDrill => !IsAggregate && HasChildren;
}

/// <summary>
/// DirNode 树 → 一层 treemap 色块。只展开「当前焦点目录的直接子目录」，
/// 子目录自己的子孙计入它的面积（下钻时再展开）。
/// </summary>
public static class TreemapModel
{
    /// <summary>一层最多画多少个色块；超出部分折叠成「其他 N 个目录」一块。</summary>
    public const int DefaultMaxCells = 240;

    /// <summary>色块数量上限（含聚合块），超过这个数的层会被截断。</summary>
    public static IReadOnlyList<TreemapCell> Build(
        DirNode focus, KnownPaths? known, int maxCells = DefaultMaxCells)
    {
        var children = focus.Children
            .Where(c => !c.IsReparsePoint && c.AllocatedSize > 0)
            .OrderByDescending(c => c.AllocatedSize)
            .ToList();
        if (children.Count == 0) return [];

        long denominator = focus.AllocatedSize > 0
            ? focus.AllocatedSize
            : children.Sum(c => c.AllocatedSize);

        int keep = children.Count;
        if (maxCells > 0 && children.Count > maxCells)
            keep = Math.Max(0, maxCells - 1); // 留一格给聚合块

        var cells = new List<TreemapCell>(Math.Min(children.Count, Math.Max(keep, 1)) + 1);
        for (int i = 0; i < keep; i++)
        {
            var child = children[i];
            var (cat, label) = known is null
                ? (FileCategory.Other, "其他")
                : Classifier.Classify(child.Path, known);
            cells.Add(new TreemapCell(
                Path: child.Path,
                Name: string.IsNullOrEmpty(child.Name) ? child.Path : child.Name,
                Bytes: child.AllocatedSize,
                Fraction: denominator > 0 ? child.AllocatedSize / (double)denominator : 0,
                Category: cat,
                CategoryLabel: label,
                HasChildren: child.Children.Any(c => !c.IsReparsePoint && c.AllocatedSize > 0),
                Flags: FlagsOf(child),
                MergedCount: 0,
                FileCount: child.FileCount,
                DirCount: child.DirCount));
        }

        if (keep < children.Count)
        {
            var tail = children.Skip(keep).ToList();
            long bytes = tail.Sum(c => c.AllocatedSize);
            cells.Add(new TreemapCell(
                Path: focus.Path,
                Name: $"其他 {tail.Count} 个目录",
                Bytes: bytes,
                Fraction: denominator > 0 ? bytes / (double)denominator : 0,
                Category: FileCategory.Other,
                CategoryLabel: "其他",
                HasChildren: false,
                Flags: "",
                MergedCount: tail.Count,
                FileCount: tail.Sum(c => c.FileCount),
                DirCount: tail.Sum(c => c.DirCount)));
        }

        return cells;
    }

    private static string FlagsOf(DirNode node)
    {
        var parts = new List<string>(2);
        if (node.IsInaccessible) parts.Add("部分不可访问");
        if (node.HasCloudPlaceholders) parts.Add("含云占位符");
        return string.Join("；", parts);
    }
}
