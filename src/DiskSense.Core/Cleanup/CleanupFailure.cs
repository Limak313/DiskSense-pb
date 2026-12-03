using System.IO;

namespace DiskSense.Core.Cleanup;

/// <summary>
/// 清理失败的归类。界面上"失败 31 项"必须能说清是为什么失败，否则用户看到的只是
/// 一串十六进制码，分不清"等一会儿重试就行"和"要管理员/要重启"。
/// 码的语义依据 2026-11-14 的受控实测（SHFileOperation + FOF_ALLOWUNDO）：
///   单个被独占占用的文件 → 0x20；目录里有子项被占用 → 0x7C；ACL 拒绝 → 0x78；
///   600 个文件的大目录与只读文件都能正常回收（所以"文件多/只读"不会导致失败）。
/// </summary>
public enum CleanupFailureKind
{
    /// <summary>不是失败项。</summary>
    None = 0,
    /// <summary>单个文件被其他程序独占占用（0x20 = ERROR_SHARING_VIOLATION）。</summary>
    InUse,
    /// <summary>目录里有成员被占用，整目录无法移入回收站（0x7C）。</summary>
    InUseDirectory,
    /// <summary>拒绝访问（0x78），常见于提权进程创建的临时文件。</summary>
    NoPermission,
    /// <summary>清理时对象已不存在（0x2）。</summary>
    NotFound,
    /// <summary>路径过长或结构特殊，回收站不接受，需要改用永久删除。</summary>
    RecycleUnsupported,
    /// <summary>删除前的二次安全校验未通过（对象在枚举后被换成链接、父目录变成链接，或已不再位于规则围栏内）。</summary>
    GuardRejected,
    /// <summary>其他未归类错误。</summary>
    Other,
    /// <summary>未开始清空回收站，或未收到成功完成的结果。</summary>
    RecycleBinIncomplete,
}

public static class CleanupFailure
{
    public const int SharingViolation = 0x20;
    public const int FileNotFound = 0x2;
    public const int AccessDenied = 0x78;
    public const int DirectoryContainsInUse = 0x7C;

    /// <summary>把 SHFileOperation 的返回码归类。</summary>
    public static CleanupFailureKind Classify(int code) => code switch
    {
        0 => CleanupFailureKind.None,
        SharingViolation => CleanupFailureKind.InUse,
        DirectoryContainsInUse => CleanupFailureKind.InUseDirectory,
        AccessDenied => CleanupFailureKind.NoPermission,
        FileNotFound => CleanupFailureKind.NotFound,
        _ => CleanupFailureKind.Other,
    };

    /// <summary>从永久删除抛出的异常归类。</summary>
    public static CleanupFailureKind FromException(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return CleanupFailureKind.NoPermission;
        if (ex is FileNotFoundException or DirectoryNotFoundException) return CleanupFailureKind.NotFound;
        if (ex is IOException io && io.HResult is SharingViolation) return CleanupFailureKind.InUse;
        return CleanupFailureKind.Other;
    }

    /// <summary>给人看的原因 + 该怎么办（不含错误码）。</summary>
    public static string Describe(CleanupFailureKind kind) => kind switch
    {
        CleanupFailureKind.InUse => "文件正被其他程序占用，关掉该程序后可重试",
        CleanupFailureKind.InUseDirectory => "目录里有文件正被其他程序占用，整目录移不进回收站；关掉相关程序后可重试",
        CleanupFailureKind.NoPermission => "没有删除权限（常由管理员或安装程序创建），需要以管理员身份运行",
        CleanupFailureKind.NotFound => "清理时对象已不存在（可能已被程序自己删掉）",
        CleanupFailureKind.RecycleUnsupported => "路径过长或结构特殊，回收站不支持，需改用永久删除",
        CleanupFailureKind.GuardRejected => "对象在清理前被替换成链接或移到规则范围外，安全校验已中止该项（未删除任何内容）",
        CleanupFailureKind.RecycleBinIncomplete => "清空回收站未完成",
        _ => "回收站拒绝该对象",
    };

    /// <summary>完整失败文案：原因（代码 0xXXXXXXXX）。</summary>
    public static string Message(CleanupFailureKind kind, int code) =>
        $"{Describe(kind)}（代码 0x{code:X8}）";

    /// <summary>
    /// 按原因汇总失败项，例如「被占用 27 项 / 无权限 2 项」；没有失败返回 null。
    /// 单文件占用与整目录占用合并成「被占用」——对用户是同一件事：有程序在用它。
    /// </summary>
    public static string? Summary(IEnumerable<CleanupItemResult> items)
    {
        var failed = items.Where(i => !i.Ok).ToList();
        if (failed.Count == 0) return null;

        var inUse = failed.Count(i => i.FailureKind is CleanupFailureKind.InUse or CleanupFailureKind.InUseDirectory);
        var noPerm = failed.Count(i => i.FailureKind == CleanupFailureKind.NoPermission);
        var gone = failed.Count(i => i.FailureKind == CleanupFailureKind.NotFound);
        var unsupported = failed.Count(i => i.FailureKind == CleanupFailureKind.RecycleUnsupported);
        var guarded = failed.Count(i => i.FailureKind == CleanupFailureKind.GuardRejected);
        var binIncomplete = failed.Count(i => i.FailureKind == CleanupFailureKind.RecycleBinIncomplete);
        var other = failed.Count - inUse - noPerm - gone - unsupported - guarded - binIncomplete;

        var parts = new List<string>(5);
        if (inUse > 0) parts.Add($"被占用 {inUse} 项");
        if (noPerm > 0) parts.Add($"无权限 {noPerm} 项");
        if (gone > 0) parts.Add($"已不存在 {gone} 项");
        if (unsupported > 0) parts.Add($"回收站不支持 {unsupported} 项");
        if (guarded > 0) parts.Add($"安全拦截 {guarded} 项");
        if (binIncomplete > 0) parts.Add($"回收站清空未完成 {binIncomplete} 项");
        if (other > 0) parts.Add($"其他 {other} 项");
        return string.Join(" / ", parts);
    }

    /// <summary>失败项里最该先给用户看的那一条（按原因优先级）。</summary>
    public static string? TopHint(IEnumerable<CleanupItemResult> items)
    {
        var failed = items.Where(i => !i.Ok).ToList();
        if (failed.Count == 0) return null;
        foreach (var kind in new[]
                 {
                     CleanupFailureKind.InUseDirectory, CleanupFailureKind.InUse,
                     CleanupFailureKind.NoPermission, CleanupFailureKind.GuardRejected,
                     CleanupFailureKind.RecycleUnsupported,
                     CleanupFailureKind.NotFound, CleanupFailureKind.Other,
                 })
        {
            var one = failed.FirstOrDefault(i => i.FailureKind == kind);
            if (one is not null) return Describe(kind);
        }
        return null;
    }
}
