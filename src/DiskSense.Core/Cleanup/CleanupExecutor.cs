using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using DiskSense.Core.Native;
using DiskSense.Core.Rules;
using DiskSense.Core.Safety;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Cleanup;

public sealed class CleanupItemResult
{
    public required string Path { get; init; }
    public long Bytes { get; init; }
    public bool Ok { get; init; }
    public string? Error { get; init; }
    /// <summary>失败归类（Ok=true 时恒为 None）。界面按它汇总原因，不再只丢一个错误码。</summary>
    public CleanupFailureKind FailureKind { get; init; } = CleanupFailureKind.None;
    /// <summary>这一条发生的时间（UTC），CSV 导出按本地时间展示。</summary>
    public DateTime OccurredUtc { get; init; } = DateTime.UtcNow;
}

public sealed class CleanupReport
{
    public required string RuleId { get; init; }
    public required string RuleTitle { get; init; }
    /// <summary>recycle | permanent | empty-recycle-bin | command</summary>
    public required string Mode { get; set; }
    public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
    public DateTime EndedUtc { get; set; }
    public List<CleanupItemResult> Items { get; } = new();
    public long BytesDeleted { get; set; }
    public int OkCount { get; set; }
    public int FailCount { get; set; }
    public string? CommandOutput { get; set; }
    public bool CommandOk { get; set; }
    public string? LogFile { get; set; }
    public string? LogError { get; set; }

    public bool OverallOk => FailCount == 0;
}

/// <summary>
/// 清理执行器：唯一允许真正删除文件的组件。
/// 每个待删条目都必须先通过 Guard.ValidateEntry。
/// </summary>
public static partial class CleanupExecutor
{
    /// <summary>回收站删除的最大路径长度（SHFileOperation 不支持 \\?\ 长路径）。</summary>
    private const int MaxRecyclePathLength = 240;

    public static CleanupReport Execute(CleanupRule rule, bool forcePermanent = false,
        CancellationToken ct = default, Action<string>? progress = null,
        IReadOnlySet<string>? onlyPaths = null)
    {
        return rule.Kind switch
        {
            RuleAction.Recycle => ExecuteDelete(rule, permanent: forcePermanent, ct, progress, onlyPaths, audit: true),
            RuleAction.Permanent => ExecuteDelete(rule, permanent: true, ct, progress, onlyPaths, audit: true),
            RuleAction.EmptyRecycleBin => ExecuteEmptyRecycleBin(rule),
            RuleAction.Command => throw new InvalidOperationException(
                "command 规则必须经 CommandRunner（提权助手内）执行"),
            _ => throw new InvalidOperationException($"未知动作: {rule.Action}"),
        };
    }

    internal static CleanupReport ExecuteElevated(CleanupRule rule) => rule.Kind switch
    {
        RuleAction.Recycle => ExecuteDelete(rule, false, default, null, null, audit: false),
        RuleAction.Permanent => ExecuteDelete(rule, true, default, null, null, audit: false),
        _ => throw new InvalidOperationException("未知的提权删除动作。"),
    };

    private static CleanupReport ExecuteDelete(CleanupRule rule, bool permanent,
        CancellationToken ct, Action<string>? progress, IReadOnlySet<string>? onlyPaths, bool audit)
    {
        var report = new CleanupReport
        {
            RuleId = rule.Id,
            RuleTitle = rule.Title,
            Mode = permanent ? "permanent" : "recycle",
        };

        foreach (var target in rule.Targets)
        {
            ct.ThrowIfCancellationRequested();
            var expanded = Environment.ExpandEnvironmentVariables(target.Path);
            var mode = target.Mode?.ToLowerInvariant() ?? "contents";
            foreach (var dir in Rules.TargetExpander.Expand(expanded))
            {
                if (mode == "file")
                {
                    var file = Guard.ValidateTarget(rule, dir, "contents");
                    if (File.Exists(file) && (onlyPaths is null || onlyPaths.Contains(file)))
                        DeleteOne(rule, file, isDirectory: false, permanent, report, progress,
                            DeleteScope.TargetContents);
                    continue;
                }

                var root = Guard.ValidateTarget(rule, dir, mode);
                if (!Directory.Exists(root))
                    continue;

                if (mode == "whole")
                {
                    // whole 模式：目标本身已经过 ValidateTarget 全套校验
                    if (onlyPaths is null || onlyPaths.Contains(root))
                        DeleteOne(rule, root, isDirectory: true, permanent, report, progress,
                            DeleteScope.WholeTarget);
                    continue;
                }

                if (mode == "files")
                {
                    // files 模式：递归查找匹配规则的文件（不删目录），每个文件单独过 Guard；
                    // onlyPaths 非空时只处理用户勾选的子集
                    foreach (var file in ListEntries(root, rule, recursiveFiles: true))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (onlyPaths is not null && !onlyPaths.Contains(file))
                            continue;
                        Guard.ValidateEntry(rule, file);
                        DeleteOne(rule, file, isDirectory: false, permanent, report, progress,
                            DeleteScope.Entry);
                    }
                    continue;
                }

                // contents：逐条目删除（每个条目单独过 Guard）
                foreach (var child in ListEntries(root, rule, recursiveFiles: false))
                {
                    ct.ThrowIfCancellationRequested();
                    if (onlyPaths is not null && !onlyPaths.Contains(child))
                        continue;
                    Guard.ValidateEntry(rule, child);
                    DeleteOne(rule, child, Directory.Exists(child), permanent, report, progress,
                        DeleteScope.Entry);
                }
            }
        }

        report.EndedUtc = DateTime.UtcNow;
        if (audit) AuditLog.Attach(report);
        return report;
    }

    private static string[] ListEntries(string root, CleanupRule rule, bool recursiveFiles)
    {
        try
        {
            // 先收集，再执行删除，避免一边枚举同一目录一边删除条目。
            return EnumerateEntries(root, recursiveFiles, ignoreInaccessible: recursiveFiles)
                .Where(path => MatchesEntry(rule, path)).ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static IEnumerable<string> EnumerateEntries(string root, bool recursiveFiles, bool ignoreInaccessible)
    {
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = recursiveFiles,
            IgnoreInaccessible = ignoreInaccessible,
            AttributesToSkip = recursiveFiles ? FileAttributes.ReparsePoint : 0,
        };
        return recursiveFiles ? Directory.EnumerateFiles(root, "*", opts)
            : Directory.EnumerateFileSystemEntries(root, "*", opts);
    }

    private static bool MatchesEntry(CleanupRule rule, string path)
    {
        var name = Path.GetFileName(path);
        return rule.MatchesInclude(name) && !rule.MatchesExclude(name);
    }

    /// <summary>删除对象的围栏类型：决定二次校验用哪条 Guard 断言。</summary>
    private enum DeleteScope
    {
        /// <summary>规则 target 本身就是一个文件（mode=file）。</summary>
        TargetContents,
        /// <summary>target 之下的条目（contents / files 模式）。</summary>
        Entry,
        /// <summary>target 整个目录（whole 模式）。</summary>
        WholeTarget,
    }

    /// <summary>
    /// 真正删除前再断言一次（TOCTOU 收紧）。校验与删除之间无法做到原子，但要把
    /// 窗口从「枚举 → 删除」压缩到「校验 → 删除」两条相邻语句，并明确挡住三类替换：
    ///  1. 对象本身被换成链接/挂载点（删除会穿透到别处或只删链接存根）；
    ///  2. 对象的直接父目录被换成链接（路径解析会落到围栏外）；
    ///  3. 对象已不再位于规则 target 内 / 已落到受保护路径（重放 Guard 全套断言）。
    /// 校验失败按单项失败记账（不中止整次清理，也不抛异常），原因归 GuardRejected。
    /// 残余窗口：GetAttributes 与 ShellFileOperation/File.Delete 之间仍非原子，
    /// 同用户恶意进程可在这个微窗口内完成替换；这是已知残余风险（见设计文档）。
    /// </summary>
    private static bool RecheckBeforeDelete(CleanupRule rule, string path, DeleteScope scope,
        out CleanupFailureKind kind, out string reason)
    {
        kind = CleanupFailureKind.GuardRejected;
        reason = "";
        try
        {
            if (rule.RequiresAdmin)
                Guard.ValidateNoReparseAncestors(rule, path);
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                reason = "对象在清理前变成了链接/挂载点，拒绝删除（避免只删链接或穿透到链接目标）";
                return false;
            }

            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent) &&
                (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
            {
                reason = $"父目录在清理前变成了链接/挂载点（{parent}），路径可能已解析到别处，拒绝删除";
                return false;
            }

            switch (scope)
            {
                case DeleteScope.Entry:
                    Guard.ValidateEntry(rule, path);
                    break;
                case DeleteScope.TargetContents:
                    Guard.ValidateTarget(rule, path, "contents");
                    break;
                case DeleteScope.WholeTarget:
                    Guard.ValidateTarget(rule, path, "whole");
                    break;
            }
            return true;
        }
        catch (GuardException ex)
        {
            reason = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            kind = CleanupFailureKind.NotFound;
            reason = CleanupFailure.Describe(CleanupFailureKind.NotFound);
            return false;
        }
        catch (Exception ex)
        {
            reason = $"删除前安全校验失败: {ex.Message}";
            return false;
        }
    }

    private static void DeleteOne(CleanupRule rule, string path, bool isDirectory, bool permanent,
        CleanupReport report, Action<string>? progress, DeleteScope scope)
    {
        if (!RecheckBeforeDelete(rule, path, scope, out var guardKind, out var guardReason))
        {
            AddFailure(report, path, 0, guardKind, 0, guardReason);
            return;
        }

        long bytes = MeasureSize(path, isDirectory);
        progress?.Invoke($"{(permanent ? "删除" : "回收站")} {path}");

        // 回收站路径先按返回码判定，把"被占用/无权限"这类可操作原因直接写进报告；
        // 永久删除走异常判定（不再有 SHFileOperation 的返回码可用）。
        if (!permanent)
        {
            if (path.Length >= MaxRecyclePathLength)
            {
                AddFailure(report, path, bytes, CleanupFailureKind.RecycleUnsupported, 0,
                    $"路径过长（{path.Length} 字符），无法移入回收站");
                return;
            }

            var (result, aborted) = ShellOps.DeleteToRecycleBin(path);
            if (result != 0)
            {
                AddFailure(report, path, bytes, CleanupFailure.Classify(result), result,
                    aborted ? "移入回收站被中止" : null);
                return;
            }
            if (aborted)
            {
                AddFailure(report, path, bytes, CleanupFailureKind.Other, 0, "移入回收站被中止");
                return;
            }

            AddSuccess(report, path, bytes);
            return;
        }

        try
        {
            if (isDirectory)
                Directory.Delete(PathEx.ToExtendedPath(path), recursive: true);
            else
                File.Delete(PathEx.ToExtendedPath(path));
            AddSuccess(report, path, bytes);
        }
        catch (Exception ex)
        {
            AddFailure(report, path, bytes, CleanupFailure.FromException(ex), 0, ex.Message);
        }
    }

    private static void AddSuccess(CleanupReport report, string path, long bytes)
    {
        report.Items.Add(new CleanupItemResult { Path = path, Bytes = bytes, Ok = true });
        report.OkCount++;
        report.BytesDeleted += bytes;
    }

    /// <summary>登记失败项。code != 0 时用统一的「原因（代码 0x…）」文案，否则用调用方给的文案。</summary>
    private static void AddFailure(CleanupReport report, string path, long bytes,
        CleanupFailureKind kind, int code, string? message)
    {
        var text = code != 0 ? CleanupFailure.Message(kind, code) : message ?? CleanupFailure.Describe(kind);
        report.Items.Add(new CleanupItemResult
        {
            Path = path,
            Bytes = bytes,
            Ok = false,
            Error = text,
            FailureKind = kind,
        });
        report.FailCount++;
    }

    /// <summary>
    /// 递归统计子树大小（删除前的记账）。ReparsePoint 显式跳过——
    /// 递归枚举默认跟随 junction，环状链接会导致无限下钻。
    /// </summary>
    private static long MeasureSize(string path, bool isDirectory)
    {
        try
        {
            if (!isDirectory)
                return new FileInfo(path).Length;
            // junction/symlink 顶点：删除的只是链接本身（约 0 字节），不得穿透统计目标内容
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return 0;
            long sum = 0;
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var f in Directory.EnumerateFiles(path, "*", opts))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch
        {
            return 0;
        }
    }

    private static CleanupReport ExecuteEmptyRecycleBin(CleanupRule rule)
    {
        var report = new CleanupReport
        {
            RuleId = rule.Id,
            RuleTitle = rule.Title,
            Mode = "empty-recycle-bin",
        };
        try
        {
            int hr = ShellOps.EmptyRecycleBin();
            if (hr != 0)
                throw new IOException($"清空回收站失败 (0x{hr:X8})");
            report.Items.Add(new CleanupItemResult { Path = "<回收站>", Ok = true });
            report.OkCount++;
        }
        catch (Exception ex)
        {
            report.Items.Add(new CleanupItemResult
            {
                Path = "<回收站>", Ok = false, Error = ex.Message,
                FailureKind = CleanupFailureKind.Other,
            });
            report.FailCount++;
        }
        report.EndedUtc = DateTime.UtcNow;
        var audit = AuditLog.Append(report);
        report.LogFile = audit.Path;
        report.LogError = audit.Error;
        return report;
    }
}
