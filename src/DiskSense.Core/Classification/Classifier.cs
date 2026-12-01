namespace DiskSense.Core.Classification;

/// <summary>
/// 路径 → 类别归因。按“最具体优先”的顺序匹配，第一个命中即返回。
/// </summary>
public static class Classifier
{
    private static readonly string[] SystemVolumeFileNames =
        ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "dumpstack.log.tmp"];

    private static readonly string[] SystemDirNames =
        ["$recycle.bin", "system volume information", "recovery", "$windows.~bt", "$windows.~ws", "windows.old"];

    /// <summary>开发缓存目录名（任意层级命中即算）。</summary>
    private static readonly string[] DevCacheDirNames =
    [
        ".nuget", "npm-cache", "pnpm-store", ".pnpm-store", "yarn",
        "pip", "gradle", ".m2", ".cargo", ".gradle",
        "d3dscache", "dxcache", "glcache", "shadercache",
    ];

    public static (FileCategory Category, string Label) Classify(string displayPath, KnownPaths known)
    {
        var p = displayPath.TrimEnd('\\');
        var name = Path.GetFileName(p);
        var parent = Path.GetDirectoryName(p) ?? "";

        // 1. 卷根的系统文件与系统目录（任意卷）
        if (SystemVolumeFileNames.Contains(name.ToLowerInvariant()) && IsVolumeRoot(parent))
            return (FileCategory.System, "虚拟内存/休眠文件");
        foreach (var sys in SystemDirNames)
            if (string.Equals(name, sys, StringComparison.OrdinalIgnoreCase) && IsVolumeRoot(parent))
                return (FileCategory.System, "系统卷目录");

        // 2. Windows 目录内部（细分）
        var sysRoot = Utils.PathEx.Normalize(known.SystemRoot);
        if (sysRoot.Length > 0 && Utils.PathEx.IsUnderOrEqual(p, sysRoot))
        {
            // p 与 sysRoot 都经过 Normalize，长度必然一致可比；仍加长度护栏防回归
            var rel = p.Length > sysRoot.Length ? p[sysRoot.Length..].TrimStart('\\') : "";
            var first = rel.Split('\\')[0].ToLowerInvariant();
            var label = first switch
            {
                "winsxs" => "WinSxS 组件存储",
                "installer" => "Windows Installer 缓存",
                "softwaredistribution" => "Windows Update 缓存",
                "temp" => "系统临时文件",
                "minidump" or "livekernelreports" => "系统崩溃转储",
                "serviceprofiles" => "系统服务数据",
                "system32" or "syswow64" => "系统核心文件",
                _ => "Windows 目录",
            };
            return (FileCategory.System, label);
        }

        // 3. 开发缓存（优先于应用数据，可能位于 AppData 或用户目录内）
        foreach (var seg in p.Split('\\'))
            if (DevCacheDirNames.Contains(seg.ToLowerInvariant()))
                return (FileCategory.DevCache, "开发工具缓存");

        // 4. 程序安装目录 / 全局程序数据
        if (known.ProgramFiles.Length > 0 && Utils.PathEx.IsUnderOrEqual(p, known.ProgramFiles))
            return (FileCategory.AppData, "程序文件");
        if (known.ProgramFilesX86.Length > 0 && Utils.PathEx.IsUnderOrEqual(p, known.ProgramFilesX86))
            return (FileCategory.AppData, "程序文件 (x86)");
        if (known.ProgramData.Length > 0 && Utils.PathEx.IsUnderOrEqual(p, known.ProgramData))
            return (FileCategory.AppData, "全局程序数据");

        // 5. 用户 AppData
        if (known.LocalAppData.Length > 0 && Utils.PathEx.IsUnderOrEqual(p, known.LocalAppData))
        {
            if (p.Contains("\\Packages\\", StringComparison.OrdinalIgnoreCase))
                return (FileCategory.AppData, "商店应用数据");
            return (FileCategory.AppData, "应用数据 (Local)");
        }
        if (known.RoamingAppData.Length > 0 && Utils.PathEx.IsUnderOrEqual(p, known.RoamingAppData))
            return (FileCategory.AppData, "应用数据 (Roaming)");

        // 6. 个人已知目录
        var personal = new (string Root, string Label)[]
        {
            (known.Desktop, "桌面"), (known.Documents, "文档"), (known.Pictures, "图片"),
            (known.Videos, "视频"), (known.Music, "音乐"), (known.Downloads, "下载"),
            (known.OneDrive ?? "", "OneDrive"),
        };
        foreach (var (root, label) in personal)
            if (root.Length > 0 && Utils.PathEx.IsUnderOrEqual(p, root))
                return (FileCategory.Personal, label);

        // 7. 用户目录下其余内容 → 默认按个人文件
        if (Utils.PathEx.IsUnderOrEqual(p, known.UserProfile))
            return (FileCategory.Personal, "用户目录其他");

        return (FileCategory.Other, "其他");
    }

    private static bool IsVolumeRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && path.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }
}
