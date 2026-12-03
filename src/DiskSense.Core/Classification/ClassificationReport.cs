using DiskSense.Core.Models;

namespace DiskSense.Core.Classification;

/// <summary>扫描结果的三类归因报告（CLI 与 GUI 共用）。</summary>
public sealed class ClassificationReport
{
    public Dictionary<FileCategory, CategoryStat> Categories { get; set; } = new();
    public List<(string Label, long Bytes)> PersonalTopDirs { get; set; } = new();
    public List<(string Path, long Bytes)> PersonalTopFiles { get; set; } = new();
    public List<AppUsage> Apps { get; init; } = new();

    public static ClassificationReport Build(ScanResult scan, KnownPaths known, int topN = 20,
        CancellationToken ct = default)
    {
        var categories = new Dictionary<FileCategory, (long l, long a, long f, long d)>();
        var report = new ClassificationReport
        {
            Apps = AppInventory.Collect(scan, ct),
        };

        // 深度优先：每个目录的直接统计归入其路径所属类别（不重复计子树）
        var stack = new Stack<DirNode>();
        stack.Push(scan.Root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var n = stack.Pop();
            foreach (var c in n.Children)
                if (!c.IsReparsePoint)
                    stack.Push(c);

            var (cat, _) = Classifier.Classify(n.Path, known);
            var cur = categories.TryGetValue(cat, out var v) ? v : (l: 0L, a: 0L, f: 0L, d: 0L);
            categories[cat] = (
                cur.l + n.DirectLogicalSize,
                cur.a + n.DirectAllocatedSize,
                cur.f + n.DirectFileCount,
                cur.d + n.DirectDirCount);
        }

        report.Categories = categories.ToDictionary(
            kv => kv.Key,
            kv => new CategoryStat(kv.Value.l, kv.Value.a, kv.Value.f, kv.Value.d));

        // 个人目录 TopN：找到各个人根目录节点，取其一级子目录的子树体积
        var personalDirs = new List<(string Label, long Bytes)>();
        foreach (var (root, label) in new (string Root, string Label)[]
        {
            (known.Desktop, "桌面"), (known.Documents, "文档"), (known.Pictures, "图片"),
            (known.Videos, "视频"), (known.Music, "音乐"), (known.Downloads, "下载"),
            (known.OneDrive ?? "", "OneDrive"),
        })
        {
            if (root.Length == 0) continue;
            var node = FindNode(scan.Root, root);
            if (node is null) continue;
            foreach (var c in node.Children.Where(c => !c.IsReparsePoint && c.AllocatedSize > 0))
                personalDirs.Add(($"{label}\\{c.Name}", c.AllocatedSize));
        }
        report.PersonalTopDirs = personalDirs
            .OrderByDescending(x => x.Bytes).Take(topN).ToList();

        // 个人大文件：从全局 TopFiles 过滤
        report.PersonalTopFiles = scan.TopFiles
            .Where(f => !f.IsCloudPlaceholder)
            .Where(f => Classifier.Classify(f.FullPath, known).Category
                is FileCategory.Personal or FileCategory.Other)
            .Take(topN)
            .Select(f => (f.FullPath, f.LogicalSize))
            .ToList();

        return report;
    }

    /// <summary>在扫描树中按路径逐段查找节点。</summary>
    private static DirNode? FindNode(DirNode root, string displayPath)
    {
        var target = Utils.PathEx.Normalize(displayPath);
        var rootNorm = Utils.PathEx.Normalize(root.Path);
        if (Utils.PathEx.IsUnderOrEqual(target, rootNorm) && target != rootNorm)
            target = target.Length > rootNorm.Length
                ? target[rootNorm.Length..].TrimStart('\\')
                : "";
        else if (target == rootNorm)
            return root;
        else
            return null;

        var current = root;
        foreach (var seg in target.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Children.FirstOrDefault(c =>
                string.Equals(c.Name, seg, StringComparison.OrdinalIgnoreCase) && !c.IsReparsePoint);
            if (current is null)
                return null;
        }
        return current;
    }
}
