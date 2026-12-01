using DiskSense.Core.Models;

namespace DiskSense.Core.Snapshots;

public sealed record SnapshotDirectoryChange(
    string Key, string Path, long? BeforeBytes, long? AfterBytes)
{
    public long Delta => (AfterBytes ?? 0) - (BeforeBytes ?? 0);
}

public sealed record SnapshotComparisonFrame(
    SnapshotDirectoryChange Scope, string? ParentKey,
    IReadOnlyList<SnapshotDirectoryChange> Changes, int GrowthCount, int ShrinkCount);

/// <summary>两个同根、同扫描语义的目录树。按相对路径对比，体积包含整个子树。</summary>
public sealed class SnapshotComparison
{
    public const int LimitPerDirection = 100;

    private readonly Dictionary<string, DirNode> _before;
    private readonly Dictionary<string, DirNode> _after;
    public long BeforeId { get; }
    public long AfterId { get; }
    public DateTime BeforeUtc { get; }
    public DateTime AfterUtc { get; }
    public IReadOnlyList<string> Warnings { get; }

    internal SnapshotComparison(long firstId, SnapshotLoad first, long secondId, SnapshotLoad second)
    {
        if (first.Result is null)
            throw new InvalidOperationException($"无法载入 #{firstId}。{string.Join("；", first.InvalidReasons)}");
        if (second.Result is null)
            throw new InvalidOperationException($"无法载入 #{secondId}。{string.Join("；", second.InvalidReasons)}");
        if (!string.Equals(first.ScannerVersion, second.ScannerVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"扫描口径不同（#{firstId} {first.ScannerVersion} / #{secondId} {second.ScannerVersion}）。请选择相同口径。");
        if (string.IsNullOrWhiteSpace(first.VolumeSerial) || string.IsNullOrWhiteSpace(second.VolumeSerial) ||
            !string.Equals(first.VolumeSerial, second.VolumeSerial, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("无法确认两份快照来自同一卷。请选择卷序列号一致的快照。");

        if (first.CreatedUtc > second.CreatedUtc || (first.CreatedUtc == second.CreatedUtc && firstId > secondId))
        {
            (firstId, secondId) = (secondId, firstId);
            (first, second) = (second, first);
        }

        BeforeId = firstId;
        AfterId = secondId;
        BeforeUtc = first.CreatedUtc;
        AfterUtc = second.CreatedUtc;
        _before = Index(first.Result!.Root);
        _after = Index(second.Result!.Root);
        var warnings = new List<string>();
        AddWarnings(warnings, firstId, first);
        AddWarnings(warnings, secondId, second);
        Warnings = warnings;
    }

    public SnapshotComparisonFrame BuildFrame(string scopeKey = "")
    {
        _before.TryGetValue(scopeKey, out var before);
        _after.TryGetValue(scopeKey, out var after);
        if (before is null && after is null) throw new ArgumentException("目录不在这两份快照内。", nameof(scopeKey));

        var growth = new List<SnapshotDirectoryChange>();
        var shrink = new List<SnapshotDirectoryChange>();
        AddChanges(before, scopeKey, _after, fromBefore: true, growth, shrink);
        AddChanges(after, scopeKey, _before, fromBefore: false, growth, shrink);

        var rows = growth.OrderByDescending(change => change.Delta).ThenBy(change => change.Key, StringComparer.Ordinal)
            .Take(LimitPerDirection)
            .Concat(shrink.OrderBy(change => change.Delta).ThenBy(change => change.Key, StringComparer.Ordinal)
                .Take(LimitPerDirection))
            .ToArray();
        string? parent = scopeKey.Length == 0 ? null : scopeKey[..Math.Max(0, scopeKey.LastIndexOf('\\'))];
        return new SnapshotComparisonFrame(MakeChange(scopeKey, before, after), parent, rows, growth.Count, shrink.Count);
    }

    private static SnapshotDirectoryChange MakeChange(string key, DirNode? before, DirNode? after)
        => new(key, (after ?? before)!.Path, before?.AllocatedSize, after?.AllocatedSize);

    private static void AddChanges(DirNode? scope, string scopeKey, Dictionary<string, DirNode> other,
        bool fromBefore, List<SnapshotDirectoryChange> growth, List<SnapshotDirectoryChange> shrink)
    {
        if (scope is null) return;
        foreach (var (key, node) in Walk(scope, scopeKey))
        {
            if (key == scopeKey) continue;
            other.TryGetValue(key, out var counterpart);
            if (!fromBefore && counterpart is not null) continue;
            var change = fromBefore ? MakeChange(key, node, counterpart) : MakeChange(key, null, node);
            if (change.Delta > 0) growth.Add(change);
            else if (change.Delta < 0) shrink.Add(change);
        }
    }

    private static Dictionary<string, DirNode> Index(DirNode root)
        => Walk(root, "").ToDictionary(pair => pair.Key, pair => pair.Node, StringComparer.Ordinal);

    private static IEnumerable<(string Key, DirNode Node)> Walk(DirNode root, string rootKey)
    {
        var pending = new Stack<(string Key, DirNode Node)>();
        pending.Push((rootKey, root));
        while (pending.TryPop(out var item))
        {
            yield return item;
            foreach (var child in item.Node.Children)
            {
                var key = item.Key.Length == 0 ? child.Name : item.Key + "\\" + child.Name;
                pending.Push((key, child));
            }
        }
    }

    private static void AddWarnings(List<string> warnings, long id, SnapshotLoad load)
    {
        var issues = load.StaleReasons.ToList();
        if (load.Result!.InaccessibleCount > 0)
            issues.Add($"{load.Result.InaccessibleCount} 个目录部分不可访问");
        if (load.Result.WasCancelled) issues.Add("扫描已取消，结果不完整");
        if (load.CoverageWarning is { } warning) issues.Add(warning);
        if (issues.Count > 0) warnings.Add($"快照 #{id}：{string.Join("；", issues)}");
    }
}
