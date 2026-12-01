using DiskSense.Core.Rules;
using DiskSense.Core.Safety;

namespace DiskSense.Core.Cleanup;

public sealed record CleanupPreviewEntry(string Path, bool IsDirectory);

public sealed record CleanupPreview(
    IReadOnlyList<CleanupPreviewEntry> Entries,
    IReadOnlyList<string> UnreadableTargets,
    int SkippedCount);

public static partial class CleanupExecutor
{
    /// <summary>只读预览，返回与清理执行粒度一致的文件或整个目录。</summary>
    public static CleanupPreview Preview(CleanupRule rule, IReadOnlySet<string>? onlyPaths = null,
        CancellationToken ct = default)
    {
        if (rule.Kind is not (RuleAction.Recycle or RuleAction.Permanent))
            return new CleanupPreview([], [], 0);

        var entries = new List<CleanupPreviewEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skipped = 0;

        foreach (var target in rule.Targets)
        {
            var expanded = Environment.ExpandEnvironmentVariables(target.Path);
            var mode = target.Mode?.ToLowerInvariant() ?? "contents";
            foreach (var path in TargetExpander.Expand(expanded))
            {
                ct.ThrowIfCancellationRequested();
                var root = path;
                try
                {
                    root = Guard.ValidateTarget(rule, path, mode == "file" ? "contents" : mode);
                    var attributes = File.GetAttributes(root);
                    bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        skipped++;
                        continue;
                    }
                    if (mode == "file" || mode == "whole")
                    {
                        if (isDirectory == (mode == "whole"))
                            Add(root, isDirectory, isDirectory ? DeleteScope.WholeTarget : DeleteScope.TargetContents);
                        continue;
                    }
                    if (!isDirectory)
                        continue;

                    foreach (var entry in EnumerateEntries(root, recursiveFiles: mode == "files", ignoreInaccessible: false))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (MatchesEntry(rule, entry))
                            Add(entry, mode != "files" && Directory.Exists(entry), DeleteScope.Entry);
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // 目标已经不存在。
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    unreadable.Add(root);
                }
                catch (GuardException)
                {
                    skipped++;
                }
            }
        }

        return new CleanupPreview(entries, unreadable.ToArray(), skipped);

        void Add(string path, bool isDirectory, DeleteScope scope)
        {
            if ((onlyPaths is not null && !onlyPaths.Contains(path)) || !seen.Add(path))
                return;
            if (RecheckBeforeDelete(rule, path, scope, out _, out _))
                entries.Add(new CleanupPreviewEntry(path, isDirectory));
            else
                skipped++;
        }
    }
}
