using DiskSense.Core.Classification;
using DiskSense.Core.Rules;
using DiskSense.Core.Utils;
using System.IO.Enumeration;

namespace DiskSense.Core.Safety;

/// <summary>Guard 拒绝删除时抛出；消息面向用户。</summary>
public sealed class GuardException(string message) : Exception(message);

/// <summary>
/// 删除前的安全断言（本产品的生命线）。
/// 原则：不存在接受裸路径的清理入口——所有删除请求必须携带规则，
/// 由 Guard 验证“目标 ∈ 规则声明的根 且 ∉ 保护清单”。
///
/// 保护语义分三层：
///  1. 等于即拒绝：卷根、C:\Windows、用户目录本体、各已知目录本体……
///     （AppData 的“子目录”不在等值保护内——缓存规则必须能写 AppData 深处）
///  2. Windows 子树：默认整棵拒绝，仅放行显式窄白名单（Temp/Minidump 等）；
///     WinSxS、Installer、System32 等永不放行，只能走 DISM 官方命令。
///  3. 规则围栏：条目必须严格位于规则声明的 target 之内（ValidateEntry）。
/// </summary>
public static class Guard
{
    private static readonly Lazy<KnownPaths> Known = new(KnownPaths.Resolve);

    /// <summary>等值保护清单：路径与此清单中的任何一项相等即拒绝（含其自身）。</summary>
    public static IReadOnlyList<string> ProtectedRoots { get; } = BuildProtectedRoots();

    /// <summary>
    /// Windows 子树内允许直接清理的白名单（对应 rules/safe.yaml 中的系统级条目）。
    /// 白名单之外的一切 Windows 子树路径一律拒绝——包括 WinSxS、Installer、System32。
    /// </summary>
    public static IReadOnlyList<string> WindowsSubtreeAllows { get; } =
    [
        @"%SystemRoot%\Temp",
        @"%SystemRoot%\Minidump",
        @"%SystemRoot%\MEMORY.DMP",
        @"%SystemRoot%\SoftwareDistribution\Download",
        @"%SystemRoot%\ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache",
    ];

    /// <summary>公共下载目录（%PUBLIC%\Downloads）：与用户下载目录同级对待。</summary>
    private static string PublicDownloads
    {
        get
        {
            try { return Environment.GetEnvironmentVariable("PUBLIC") is { Length: > 0 } p ? p + "\\Downloads" : ""; }
            catch { return ""; }
        }
    }

    /// <summary>
    /// files 模式的结构性禁用锚点 = 保护清单 − 用户收纳目录
    /// （Downloads/Desktop/Documents/Pictures/Videos/Music/公共下载）。
    ///
    /// files 的锚点只是一次"递归枚举的起点"，锚点自身永不被删；配一个写宽了的 include
    /// 就会横扫锚点以下全部文件。因此结构性路径（卷根、C:\Windows、C:\Users、用户目录本体、
    /// Program Files(X86)、ProgramData、AppData 本体、WindowsApps、OneDrive 本体）必须与
    /// contents/whole 一样等于即拒——否则一条规则配错就能清空全盘或全用户目录。
    /// 用户收纳目录与自定义目录（如 D:\Downloads）仍可作锚点，这正是安装包规则需要的。
    /// </summary>
    private static readonly IReadOnlyList<string> FilesAnchorDenied = BuildFilesAnchorDenied();

    private static IReadOnlyList<string> BuildFilesAnchorDenied()
    {
        var k = Known.Value;
        var userContent = new[]
        {
            k.Desktop, k.Documents, k.Pictures, k.Videos, k.Music, k.Downloads, PublicDownloads,
        }.Where(d => !string.IsNullOrEmpty(d)).ToList();
        return ProtectedRoots
            .Where(r => !userContent.Any(d => string.Equals(d, r, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static IReadOnlyList<string> BuildProtectedRoots()
    {
        var k = Known.Value;
        var roots = new List<string>
        {
            k.SystemRoot,          // C:\Windows 本身
            k.UserProfile,         // 用户目录本身
            k.ProgramFiles,
            k.ProgramFilesX86,
            k.ProgramData,
            k.LocalAppData,
            k.RoamingAppData,
            k.Desktop, k.Documents, k.Pictures, k.Videos, k.Music, k.Downloads,
            PublicDownloads,
            @"C:\Program Files\WindowsApps",
        };
        if (k.OneDrive is { Length: > 0 }) roots.Add(k.OneDrive);

        var usersRoot = Path.GetDirectoryName(k.UserProfile.TrimEnd('\\'));
        if (usersRoot is { Length: > 0 }) roots.Add(usersRoot);   // C:\Users

        foreach (var drive in Environment.GetLogicalDrives())
            roots.Add(drive); // 卷根，保持 "C:\" 形式与 Normalize 输出一致

        return roots.Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// 只接受本机路径。规则面向本地磁盘（回收站/审计/删除语义都按本机定义），
    /// 网络路径（UNC）与设备路径一律拒绝：它们既不在保护清单覆盖范围内，
    /// 也无法用 GetLongPathName/回收站做可靠校验。\\?\ 前缀已在 Normalize 里剥掉。
    /// </summary>
    private static void EnsureLocalPath(CleanupRule rule, string full)
    {
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new GuardException($"[{rule.Id}] 拒绝网络或设备路径: {full}（只允许本机磁盘路径）");
    }

    /// <summary>
    /// 验证清理目标的根目录（rule target）。返回规范化后的绝对路径。
    /// contents 模式下目标是“被清空的目录”，whole 模式下是“被删除的目录”。
    /// </summary>
    public static string ValidateTarget(CleanupRule rule, string targetPath, string mode)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new GuardException($"[{rule.Id}] 目标路径为空");

        var expanded = Environment.ExpandEnvironmentVariables(targetPath);
        if (!Path.IsPathRooted(expanded))
            throw new GuardException($"[{rule.Id}] 目标不是绝对路径: {targetPath}");
        if (expanded.Contains('*') || expanded.Contains('?'))
            throw new GuardException($"[{rule.Id}] 目标含未展开的通配符: {expanded}（应先展开再校验）");

        string full;
        try { full = AntiAliasNormalize(expanded); }
        catch (Exception ex) { throw new GuardException($"[{rule.Id}] 目标路径无法规范化: {targetPath} — {ex.Message}"); }

        EnsureLocalPath(rule, full);

        // 1. 等值保护。
        //    contents/whole：锚点本身会被清空或删除，一律拒绝。
        //    files：锚点只作递归枚举的基准，锚点自身永不被删——因此允许用
        //    Downloads/Desktop 这类"用户收纳目录"当锚点（安装包规则正是如此）。
        //    但结构性高危路径（卷根、C:\Windows、C:\Users、用户目录本体、Program Files(X86)、
        //    ProgramData、AppData 本体、WindowsApps、OneDrive 本体）对 files 同样等于即拒，
        //    否则一条 include 写宽的规则就能横扫全盘或全用户目录。
        bool isFilesMode = string.Equals(mode, "files", StringComparison.OrdinalIgnoreCase);
        foreach (var root in isFilesMode ? FilesAnchorDenied : ProtectedRoots)
        {
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
                throw new GuardException(isFilesMode
                    ? $"[{rule.Id}] files 模式不允许以该路径为锚点: {full}（锚点须落在用户收纳目录或自定义目录内）"
                    : $"[{rule.Id}] 拒绝操作受保护路径: {full}");
        }

        // 2. Windows 子树：白名单之外一律拒绝（含 C:\Windows 本身）
        EnsureWindowsSubtreeAllowed(rule, full);

        // whole 模式删除整个目录：若是链接存根，拒绝
        if ((mode?.ToLowerInvariant() ?? "") == "whole" && Directory.Exists(full) &&
            (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new GuardException($"[{rule.Id}] 拒绝整目录删除链接/挂载点: {full}");

        return full;
    }

    /// <summary>
    /// 验证单个待删除条目：必须严格位于该规则的某个 target 之内。
    /// 通配 target 采用逐段匹配（固定段相等、通配段 MatchesSimpleExpression），
    /// 而非只取固定前缀——保证“即使上游有 bug，围栏也兜得住”。
    /// </summary>
    public static string ValidateEntry(CleanupRule rule, string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath))
            throw new GuardException($"[{rule.Id}] 条目路径为空");
        if (entryPath.Contains('*') || entryPath.Contains('?'))
            throw new GuardException($"[{rule.Id}] 条目含通配符: {entryPath}");

        string full;
        try { full = AntiAliasNormalize(entryPath); }
        catch (Exception ex) { throw new GuardException($"[{rule.Id}] 条目路径无法规范化: {entryPath} — {ex.Message}"); }

        EnsureLocalPath(rule, full);

        // 等值保护（双保险；正常流程中 target 校验已覆盖）
        foreach (var root in ProtectedRoots)
        {
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
                throw new GuardException($"[{rule.Id}] 拒绝操作受保护路径: {full}");
        }

        // Windows 子树（围栏兜底）：即使上游 target 校验被放宽（如 files 锚点取到 C:\Windows），
        // 条目级仍然不允许碰到白名单之外的系统目录。
        EnsureWindowsSubtreeAllowed(rule, full);

        foreach (var t in rule.Targets)
        {
            var expanded = Environment.ExpandEnvironmentVariables(t.Path);
            if (expanded.Contains('*') || expanded.Contains('?'))
            {
                if (EntryMatchesPattern(full, PathEx.Normalize(expanded)))
                    return full;
            }
            else
            {
                var root = PathEx.Normalize(expanded);
                if (PathEx.IsUnderOrEqual(full, root) && !full.Equals(root, StringComparison.OrdinalIgnoreCase))
                    return full;
            }
        }
        throw new GuardException($"[{rule.Id}] 条目不在规则声明的目标之内: {full}");
    }

    /// <summary>
    /// 二次防别名规范化：8.3 短名解析（GetLongPathName，不穿透 junction）
    /// + 剥离尾部点/空格（Normalize 已做）。
    /// </summary>
    private static string AntiAliasNormalize(string path)
        => Native.NativeMethods.TryGetLongPath(PathEx.Normalize(path));

    internal static void ValidateNoReparseAncestors(CleanupRule rule, string path)
    {
        var ancestors = new Stack<string>();
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            ancestors.Push(current);
        while (ancestors.TryPop(out var current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new GuardException($"[{rule.Id}] 提权路径含链接或挂载点：{current}");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
        }
    }

    /// <summary>Windows 子树断言：除显式窄白名单外，任何层级（含 C:\Windows 本身）一律拒绝。</summary>
    private static void EnsureWindowsSubtreeAllowed(CleanupRule rule, string full)
    {
        var sysRoot = Known.Value.SystemRoot;
        if (!PathEx.IsUnderOrEqual(full, sysRoot))
            return;
        bool allowed = WindowsSubtreeAllows.Any(w =>
            PathEx.IsUnderOrEqual(full, Path.Combine(sysRoot, w[@"%SystemRoot%\".Length..])));
        if (!allowed)
            throw new GuardException(
                $"[{rule.Id}] 拒绝直接删除 Windows 目录内容: {full}（系统组件只能经 DISM 等官方命令清理）");
    }

    /// <summary>条目路径是否落在通配 target 模式之内（逐段匹配，条目须更深）。</summary>
    private static bool EntryMatchesPattern(string entry, string pattern)
    {
        var entrySegs = entry.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var patSegs = pattern.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (entrySegs.Length <= patSegs.Length)
            return false; // 必须严格位于 target 之下
        for (int i = 0; i < patSegs.Length; i++)
        {
            if (patSegs[i].Contains('*') || patSegs[i].Contains('?'))
            {
                if (!FileSystemName.MatchesSimpleExpression(patSegs[i], entrySegs[i], ignoreCase: true))
                    return false;
            }
            else if (!string.Equals(patSegs[i], entrySegs[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }
}
