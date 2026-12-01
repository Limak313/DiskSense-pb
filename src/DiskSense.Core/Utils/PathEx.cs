namespace DiskSense.Core.Utils;

/// <summary>
/// 路径工具：统一处理 \\?\ 长路径前缀、规范化与“是否位于某目录下”判定。
/// 判定逻辑被 Guard 复用，必须对分隔符、大小写、尾反斜杠稳健。
/// </summary>
public static class PathEx
{
    /// <summary>转为 \\?\（或 UNC 的 \\?\UNC\）前缀形式，绕过 MAX_PATH 限制。</summary>
    public static string ToExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    /// <summary>去掉 \\?\ / \\?\UNC\ 前缀，得到可展示、可比较的常规路径。</summary>
    public static string ToDisplayPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return "\\" + path[7..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    /// <summary>
    /// 规范化为全路径：展开相对路径、去掉尾分隔符（卷根除外）、剥离尾部点/空格
    /// （Win32 常规命名空间本就不允许这类名字，存在的只是别名假象）。
    /// 不解析符号链接与 8.3 短名——那两步由 Guard 用 GetLongPathName 二次处理。
    /// </summary>
    public static string Normalize(string path)
    {
        var p = ToDisplayPath(path.Trim());
        var full = Path.GetFullPath(p);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && !full.Equals(root, StringComparison.OrdinalIgnoreCase))
            full = full.TrimEnd('\\', '/');
        // 尾部空格/点剥离（"C:\x\Documents. " → "C:\x\Documents"）
        full = full.TrimEnd();
        if (full.Length > 0 && full != root)
            full = full.TrimEnd('.');
        return full;
    }

    /// <summary>
    /// child 是否等于 parent 或位于 parent 之下（大小写不敏感、分隔符感知）。
    /// parent 可以是卷根（"C:\"）。
    /// </summary>
    public static bool IsUnderOrEqual(string child, string parent)
    {
        var c = Normalize(child);
        var p = Normalize(parent);
        if (p.Length == 0)
            return false; // 空 parent 保守拒绝
        if (string.Equals(c, p, StringComparison.OrdinalIgnoreCase))
            return true;
        // 卷根（"C:\"）自带分隔符；普通目录需补分隔符再做前缀比较
        var prefix = p.EndsWith('\\') ? p : p + "\\";
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>拼接 \\?\ 形式的父路径与子项名（parent 为卷根时已带尾反斜杠）。</summary>
    public static string JoinFsPath(string parentFsPath, string name)
        => parentFsPath.EndsWith('\\') ? parentFsPath + name : parentFsPath + "\\" + name;

    /// <summary>拼接展示路径。</summary>
    public static string JoinDisplayPath(string parentDisplayPath, string name)
        => parentDisplayPath.EndsWith('\\') ? parentDisplayPath + name : parentDisplayPath + "\\" + name;
}
