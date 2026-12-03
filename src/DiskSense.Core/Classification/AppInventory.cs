using DiskSense.Core.Models;
using Microsoft.Win32;

namespace DiskSense.Core.Classification;

/// <summary>单个应用的磁盘占用归因。</summary>
public sealed record AppUsage(
    string Name,
    string Source,          // registry | store | packages
    long Bytes,             // 扫描实测；无实测时为注册表估值
    string? InstallLocation,
    string? Version,
    bool Estimated)        // true = 来自注册表 EstimatedSize 估值
{
    public string BytesText => Utils.SizeFormat.Human(Bytes);

    public string SourceText => Source switch
    {
        "registry" => Estimated ? "注册表估值" : "注册表+实测",
        "store" => "Store 包",
        _ => Source,
    };
}

/// <summary>
/// 应用体积归因：注册表 Uninstall 键 + Store 包 + Packages 目录，
/// 与扫描结果求交，把 AppData 体积归到具体应用。
/// </summary>
public static class AppInventory
{
    private static readonly (RegistryKey Root, string SubKey)[] UninstallKeys =
    [
        (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    ];

    public static List<AppUsage> Collect(ScanResult? scan, CancellationToken ct = default)
    {
        var apps = new List<AppUsage>();

        // ---- 注册表卸载信息 ----
        var withLocation = new List<(AppUsage App, string Location)>();
        foreach (var (root, sub) in UninstallKeys)
        {
            using var key = TryOpen(root, sub);
            if (key is null) continue;
            foreach (var child in key.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var k = key.OpenSubKey(child);
                    if (k is null) continue;
                    var name = k.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (k.GetValue("SystemComponent") is int sc && sc != 0) continue; // 隐藏系统组件
                    var version = k.GetValue("DisplayVersion") as string;
                    var loc = k.GetValue("InstallLocation") as string;
                    var estKb = k.GetValue("EstimatedSize") as long? ?? k.GetValue("EstimatedSize") as int?;
                    long est = (estKb ?? 0) * 1024;

                    if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                    {
                        var app = new AppUsage(name, "registry", 0, loc, version, Estimated: false);
                        apps.Add(app);
                        withLocation.Add((app, loc));
                    }
                    else if (est > 0)
                    {
                        apps.Add(new AppUsage(name, "registry", est, null, version, Estimated: true));
                    }
                }
                catch { /* 单个注册表项损坏不影响整体 */ }
            }
        }

        // ---- 用扫描结果实测带 InstallLocation 的应用体积 ----
        if (scan is not null && withLocation.Count > 0)
        {
            // 预规范化：应用位置只算一次前缀；节点路径在遍历内只算一次
            // （此前每节点×每应用各调一次 Normalize，50 万节点 × 100 应用会慢到分钟级）
            var normalized = withLocation
                .Select(x => (x.App, Loc: Utils.PathEx.Normalize(x.Location)))
                .Select(x => (x.App, x.Loc, Prefix: x.Loc.EndsWith('\\') ? x.Loc : x.Loc + "\\"))
                .OrderByDescending(x => x.Loc.Length) // 最长前缀优先
                .ToList();
            var totals = new Dictionary<AppUsage, long>();

            Walk(scan.Root);
            void Walk(DirNode n)
            {
                ct.ThrowIfCancellationRequested();
                if (!n.IsReparsePoint)
                {
                    var nodeNorm = Utils.PathEx.Normalize(n.Path);
                    foreach (var (app, loc, prefix) in normalized)
                    {
                        if (nodeNorm.Equals(loc, StringComparison.OrdinalIgnoreCase) ||
                            nodeNorm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            totals.TryGetValue(app, out var s);
                            totals[app] = s + n.DirectAllocatedSize;
                            break; // 最长前缀已命中
                        }
                    }
                }
                foreach (var c in n.Children) Walk(c);
            }

            for (int i = 0; i < apps.Count; i++)
            {
                if (totals.TryGetValue(apps[i], out var bytes) && bytes > 0)
                    apps[i] = apps[i] with { Bytes = bytes };
            }
        }

        // ---- Store 包（Program Files\WindowsApps，需要管理员才可枚举）----
        try
        {
            var wa = @"C:\Program Files\WindowsApps";
            if (Directory.Exists(wa))
            {
                foreach (var dir in Directory.EnumerateDirectories(wa))
                {
                    var pkg = Path.GetFileName(dir);
                    var name = pkg.Split('_')[0];
                    long size = DirSizeSafe(dir);
                    if (size > 0)
                        apps.Add(new AppUsage(name, "store", size, dir, null, Estimated: false));
                }
            }
        }
        catch { /* 无权限，跳过（M3 提权后可读） */ }

        return apps
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(a => a.Bytes).First())
            .OrderByDescending(a => a.Bytes)
            .ToList();
    }

    private static RegistryKey? TryOpen(RegistryKey root, string sub)
    {
        try { return root.OpenSubKey(sub); }
        catch { return null; }
    }

    private static long DirSizeSafe(string dir)
    {
        try
        {
            long sum = 0;
            // 不穿透 reparse point（与扫描器/测量口径一致，防 junction 环）
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var f in Directory.EnumerateFiles(dir, "*", opts))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }
}
