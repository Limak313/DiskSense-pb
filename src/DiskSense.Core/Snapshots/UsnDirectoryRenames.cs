using System.IO;
using DiskSense.Core.Native;
using DiskSense.Core.Scanning;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Snapshots;

/// <summary>
/// USN 里的目录改名/移动对（RENAME_OLD_NAME + RENAME_NEW_NAME，同一 FRN）→ 旧路径到新路径的映射。
/// 只用于增量复用：改名不改变文件内容与大小，因此可以把基底子树整棵挂到新路径，省掉整树重扫。
/// 只处理目录（目录改名的收益是省一次子树重扫；文件改名由父目录重枚举自然覆盖）。
/// </summary>
internal sealed class UsnDirectoryRenames : IDirectoryRenameMap
{
    private readonly List<(string OldKey, string NewPath)> _map;
    private readonly Dictionary<string, string> _byOld;

    private UsnDirectoryRenames(List<(string OldKey, string NewPath)> map)
    {
        _map = map;
        _byOld = map.ToDictionary(m => m.OldKey, m => m.NewPath, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>实际可用的映射条数（含链式/嵌套），0 表示没有改名。</summary>
    public int Count => _map.Count;

    public bool IsEmpty => _map.Count == 0;

    /// <summary>
    /// 解析记录里的改名对。resolvedParents 必须已包含记录涉及的全部父 FRN（调用方负责"解析不全就回退全量"）。
    /// 父路径取的是**读取 journal 时**的当前路径：若父目录之后又改名，旧路径可能对不上基底，
    /// 这种映射会在增量侧因“基底里没有旧路径”被忽略（保守，只丢优化不丢正确性）。
    /// </summary>
    public static UsnDirectoryRenames Build(
        IReadOnlyList<UsnRecord> records,
        IReadOnlyDictionary<ulong, string> resolvedParents,
        string rootPath)
    {
        var pending = new Dictionary<ulong, (ulong Parent, string Name, uint Attrs)>();
        var pairs = new List<(string Old, string New)>();

        foreach (var r in records)
        {
            bool old = (r.Reason & UsnReason.RenameOldName) != 0;
            bool @new = (r.Reason & UsnReason.RenameNewName) != 0;
            if (old == @new) continue; // 同时置两位/都不置位：不是可配对的改名事件

            if (old)
            {
                pending[r.FileReferenceNumber] = (r.ParentFileReferenceNumber, r.FileName, r.FileAttributes);
                continue;
            }

            if (!pending.TryGetValue(r.FileReferenceNumber, out var o)) continue;
            pending.Remove(r.FileReferenceNumber);
            if ((o.Attrs & UsnReason.FileAttributeDirectory) == 0
                || (r.FileAttributes & UsnReason.FileAttributeDirectory) == 0)
                continue; // 文件改名/移动：收益为零，交给父目录重枚举

            if (!resolvedParents.TryGetValue(o.Parent, out var oldParent)
                || !resolvedParents.TryGetValue(r.ParentFileReferenceNumber, out var newParent))
                continue;

            var oldPath = Join(oldParent, o.Name);
            var newPath = Join(newParent, r.FileName);
            if (oldPath is null || newPath is null) continue;
            if (!PathEx.IsUnderOrEqual(oldPath, rootPath) || !PathEx.IsUnderOrEqual(newPath, rootPath))
                continue; // 移出/移入扫描根：只能走常规路径
            if (string.Equals(TrimKey(oldPath), TrimKey(rootPath), StringComparison.OrdinalIgnoreCase))
                continue; // 扫描根自身不可能被"改名"；卷根映射会让所有子路径一起漂移
            if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) continue;

            pairs.Add((oldPath, newPath));
        }

        // 长路径优先：嵌套改名（父目录与子目录同时改名）先替换深层路径，再由外层映射收口；
        // 具体应用在 IncrementalScan 里迭代到稳定，这里只做去重。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var map = new List<(string OldKey, string NewPath)>();
        foreach (var (o, n) in pairs.OrderByDescending(p => TrimKey(p.Old).Length))
        {
            if (seen.Add(TrimKey(o))) map.Add((TrimKey(o), TrimKey(n)));
        }
        return new UsnDirectoryRenames(map);
    }

    public static UsnDirectoryRenames None { get; } = new([]);

    /// <summary>
    /// 把基底的旧路径重写为新路径（可能经过多条映射，如父目录先改名、子目录再改名）。
    /// 返回 null 表示这条路径没有被任何映射命中。
    /// </summary>
    public string? Remap(string path)
    {
        var current = TrimKey(path);
        bool changed = false;
        // 每轮替换当前路径上**最长**命中的改名前缀（嵌套改名先深后浅；链式改名下一轮继续），
        // 查找走字典 + 逐级祖先，避免"每个基底目录 × 全部改名"的 O(n*m)。
        for (int round = 0; round <= _map.Count; round++)
        {
            if (!TryLongestPrefix(current, out var oldKey, out var newPath)) break;
            current = newPath + current[oldKey.Length..];
            changed = true;
        }
        return changed ? current : null;
    }

    private bool TryLongestPrefix(string path, out string oldKey, out string newPath)
    {
        var candidate = path;
        while (true)
        {
            if (_byOld.TryGetValue(candidate, out var np))
            {
                oldKey = candidate;
                newPath = np;
                return true;
            }
            var idx = candidate.LastIndexOf('\\');
            if (idx < 0) break;
            candidate = idx == 2 && candidate[1] == ':' ? candidate[..2] : candidate[..idx];
        }
        oldKey = "";
        newPath = "";
        return false;
    }

    /// <summary>这条路径是否是某条改名的顶层（用于把它的父链改为由枚举/显式挂接，避免挂到旧父目录）。</summary>
    public bool IsRenameRoot(string oldPath)
    {
        return _byOld.ContainsKey(TrimKey(oldPath));
    }

    private static string TrimKey(string path) => path.TrimEnd('\\');

    private static string? Join(string parent, string name)
    {
        if (name.Length == 0 || name.Contains('\\') || name.Contains('/')) return null;
        var p = TrimKey(parent);
        return p == "" ? null : p + "\\" + name;
    }
}
