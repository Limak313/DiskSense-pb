using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using DiskSense.Core.Utils;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace DiskSense.Core.Rules;

/// <summary>单条规则的干跑评估结果。</summary>
public sealed class RuleEvaluation
{
    public required CleanupRule Rule { get; init; }
    public long TotalBytes { get; set; }
    public long FileCount { get; set; }
    public long DirCount { get; set; }
    public bool EstimateRequiresElevation { get; internal set; }
    public bool HasCleanupCandidates => FileCount > 0 || DirCount > 0;

    public string EstimatedSizeText => EstimateRequiresElevation
        ? HasCleanupCandidates ? $"至少 {SizeFormat.Human(TotalBytes)}（需提权读取其余目标）" : "体积未知（需提权读取）"
        : HasCleanupCandidates ? SizeFormat.Human(TotalBytes) : "—";

    public List<string> MatchedTargets { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> SkippedReasons { get; } = new();
    /// <summary>PerFile 规则的逐文件明细（仅 PerFile=true 时填充，供 UI 逐个勾选）。</summary>
    public List<RuleMatchedFile> MatchedFiles { get; } = new();

    public bool IsEmpty => TotalBytes == 0 && FileCount == 0 && Warnings.Count == 0;
}

/// <summary>PerFile 规则匹配到的单个文件。</summary>
public sealed record RuleMatchedFile(string Path, long Bytes, DateTime ModifiedUtc);

/// <summary>
/// 规则引擎：加载 YAML 规则，干跑统计每条规则可释放的空间。
/// 不执行任何删除——执行见 CleanupExecutor（M3）。
/// </summary>
public static class RuleEngine
{
    public static List<CleanupRule> LoadFromDirectory(string rulesDir)
    {
        var rules = new List<CleanupRule>();
        if (!Directory.Exists(rulesDir))
            return rules;

        foreach (var file in Directory.EnumerateFiles(rulesDir, "*.yaml").Order())
        {
            try
            {
                using var reader = File.OpenText(file);
                rules.AddRange(ReadRules(reader, file));
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"解析规则文件失败: {file} — {ex.Message}", ex);
            }
        }
        return rules;
    }

    internal static List<CleanupRule> ReadRules(TextReader reader, string source)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var rules = deserializer.Deserialize<List<CleanupRule>>(reader) ?? [];
        rules.RemoveAll(rule => string.IsNullOrWhiteSpace(rule.Id));
        foreach (var rule in rules) ValidateRule(rule, source);
        return rules;
    }

    /// <summary>fail-closed：关键字段非法的规则直接拒绝加载，绝不静默降级。</summary>
    private static void ValidateRule(CleanupRule r, string file)
    {
        string[] knownActions = ["delete-recycle", "delete-permanent", "empty-recycle-bin", "command"];
        if (!knownActions.Contains(r.Action.Trim().ToLowerInvariant()))
            throw new InvalidDataException($"规则 [{r.Id}] 的 action 无法识别: \"{r.Action}\"（允许: {string.Join(", ", knownActions)}）");
        string[] knownCategories = ["safe", "cautious", "advanced"];
        if (!knownCategories.Contains(r.Category.Trim().ToLowerInvariant()))
            throw new InvalidDataException($"规则 [{r.Id}] 的 category 无法识别: \"{r.Category}\"（允许: {string.Join(", ", knownCategories)}）");
        if (r.Action.Trim().ToLowerInvariant() == "command" && string.IsNullOrWhiteSpace(r.Command))
            throw new InvalidDataException($"规则 [{r.Id}] 的 action=command 但未定义 command");
        string[] knownModes = ["contents", "whole", "file", "files"];
        foreach (var t in r.Targets)
        {
            var mode = (t.Mode ?? "contents").Trim().ToLowerInvariant();
            if (!knownModes.Contains(mode))
                throw new InvalidDataException($"规则 [{r.Id}] 的 target mode 无法识别: \"{t.Mode}\"（允许: {string.Join(", ", knownModes)}）");
        }
        if (r.PerFile && r.Kind is not (RuleAction.Recycle or RuleAction.Permanent))
            throw new InvalidDataException($"规则 [{r.Id}] 的 perFile=true 仅支持删除类动作（delete-recycle/delete-permanent）");
        // mode=files 必须靠 include 收窄文件类型：空 include 等价于"锚点下全选"，
        // 一个写错路径的规则就能清空整个目录（fail-closed）。
        if (r.Targets.Any(t => (t.Mode ?? "contents").Trim().ToLowerInvariant() == "files") &&
            (r.Include is null || r.Include.Count == 0 || r.Include.All(string.IsNullOrWhiteSpace)))
            throw new InvalidDataException(
                $"规则 [{r.Id}] 的 target mode=files 但未定义 include（files 必须按文件类型收窄，否则等价于清空锚点下全部文件）");
    }

    /// <summary>干跑：统计每条规则当前可释放的空间（不删除任何文件）。</summary>
    public static List<RuleEvaluation> EvaluateAll(IEnumerable<CleanupRule> rules, CancellationToken ct = default)
    {
        var results = new List<RuleEvaluation>();
        bool elevated = Native.NativeMethods.IsElevated();
        foreach (var rule in rules.Where(r => r.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            results.Add(Evaluate(rule, elevated));
        }
        return results;
    }

    public static RuleEvaluation Evaluate(CleanupRule rule, bool elevated)
    {
        var ev = new RuleEvaluation { Rule = rule };

        if (rule.RequiresAdmin && !elevated)
            ev.Warnings.Add("需要管理员权限，当前未提权（执行时将走提权助手）");

        // 浏览器进程检查：每类进程只查一次
        var runningBrowsers = rule.Browsers
            .Where(b => Process.GetProcessesByName(b).Length > 0)
            .ToList();
        foreach (var browser in runningBrowsers)
        {
            ev.Warnings.Add($"检测到 {browser} 正在运行，本次已跳过该规则（缓存文件可能被锁定或正在使用）");
        }
        if (runningBrowsers.Count > 0)
        {
            ev.SkippedReasons.Add("浏览器进程运行中");
            return ev;
        }

        if (rule.Kind == RuleAction.EmptyRecycleBin)
        {
            // 回收站体积由执行端统计（SHEmptyRecycleBin 无查询配套 API，干跑用 SHQueryRecycleBin，M3 实现）
            return ev;
        }

        if (rule.Kind == RuleAction.Command)
        {
            ev.SkippedReasons.Add("官方命令清理，不支持干跑统计（执行时报告结果）");
            return ev;
        }

        bool canReadWithHelper = rule.RequiresAdmin && !elevated && rule.Kind == RuleAction.Recycle && !rule.PerFile;
        foreach (var target in rule.Targets)
        {
            var expanded = Environment.ExpandEnvironmentVariables(target.Path);
            foreach (var path in TargetExpander.Expand(expanded))
            {
                try
                {
                    if (string.Equals(target.Mode, "file", StringComparison.OrdinalIgnoreCase))
                    {
                        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                            continue;
                        ev.TotalBytes += new FileInfo(path).Length;
                        ev.FileCount++;
                    }
                    else
                    {
                        if (canReadWithHelper)
                        {
                            var attributes = File.GetAttributes(path);
                            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                                continue;
                            // 默认干跑会忽略访问拒绝，先确认低权限下能枚举这个目标。
                            using var probe = Directory.EnumerateFileSystemEntries(path, "*",
                                new EnumerationOptions { IgnoreInaccessible = false }).GetEnumerator();
                            _ = probe.MoveNext();
                        }
                        else if (!Directory.Exists(path))
                        {
                            continue;
                        }
                        SumDirectory(path, target.Mode, rule, ev);
                    }
                    ev.MatchedTargets.Add(path);
                }
                catch (UnauthorizedAccessException)
                {
                    ev.EstimateRequiresElevation |= canReadWithHelper;
                }
                catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // 目标不存在，或在干跑期间已移走。
                }
            }
        }
        if (ev.EstimateRequiresElevation)
            ev.Warnings.Add("当前权限无法读取部分清理目标。确认执行后须通过管理员授权。");
        return ev;
    }

    private static void SumDirectory(string dir, string rawMode, CleanupRule rule, RuleEvaluation ev)
    {
        var mode = rawMode?.ToLowerInvariant() ?? "contents";
        if (mode == "files")
        {
            // files：递归查找匹配 Include/Exclude 的文件（只删文件，不动目录）。
            // ReparsePoint 在 AttributesToSkip 中显式排除，与执行端的递归文件枚举对齐。
            var fileOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var f in Directory.EnumerateFiles(dir, "*", fileOpts))
            {
                var name = Path.GetFileName(f);
                if (!rule.MatchesInclude(name) || rule.MatchesExclude(name))
                    continue;
                try
                {
                    var fi = new FileInfo(f);
                    ev.TotalBytes += fi.Length;
                    ev.FileCount++;
                    if (rule.PerFile)
                        ev.MatchedFiles.Add(new RuleMatchedFile(f, fi.Length, fi.LastWriteTimeUtc));
                }
                catch { /* 文件被锁定或已删除 */ }
            }
            return;
        }

        if (mode == "whole")
        {
            // whole：整棵树删除，exclude 不参与（与执行端 DeleteOne 语义一致）
            var size = GetDirSize(dir, out var files, out var dirs);
            ev.TotalBytes += size;
            ev.FileCount += files;
            ev.DirCount += dirs + 1;
            return;
        }

        // contents：清空目录内容（只枚举直接子项；exclude 只作用于直接子项名——
        // 与执行端的直接子项枚举对齐）
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", opts))
        {
            var name = Path.GetFileName(entry);
            if (!rule.MatchesInclude(name) || rule.MatchesExclude(name))
                continue;
            if (Directory.Exists(entry))
            {
                // junction/symlink 子项：删除的是链接本身（约 0 字节），不计入目标内容
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    continue;
                var size = GetDirSize(entry, out var files, out var dirs);
                ev.TotalBytes += size;
                ev.FileCount += files;
                ev.DirCount += dirs + 1;
            }
            else
            {
                try
                {
                    ev.TotalBytes += new FileInfo(entry).Length;
                    ev.FileCount++;
                }
                catch { /* 文件被锁定或已删除 */ }
            }
        }
    }

    /// <summary>
    /// 递归统计子树大小。ReparsePoint 在 AttributesToSkip 中显式排除——
    /// .NET 递归枚举默认跟随 junction，缓存目录中的 junction 环会导致无限下钻。
    /// </summary>
    private static long GetDirSize(string dir, out long files, out long dirs)
    {
        long sum = 0;
        files = 0;
        dirs = 0;
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var f in Directory.EnumerateFiles(dir, "*", opts))
        {
            try
            {
                sum += new FileInfo(f).Length;
                files++;
            }
            catch { }
        }
        foreach (var d in Directory.EnumerateDirectories(dir, "*", opts))
        {
            dirs++;
        }
        return sum;
    }
}
