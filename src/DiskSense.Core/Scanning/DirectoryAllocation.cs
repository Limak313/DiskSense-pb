using System.Diagnostics;
using DiskSense.Core.Native;

namespace DiskSense.Core.Scanning;

public sealed record DirectoryAllocationResult(long AllocatedBytes, long LogicalBytes,
    long MeasuredFiles, long DuplicateHardLinks, long UnreadableEntries);

/// <summary>对指定本地目录重新读取文件分配量，与扫描估算和持久化快照独立。</summary>
public static class DirectoryAllocation
{
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    public static DirectoryAllocationResult Measure(string path,
        CancellationToken cancellationToken = default, IProgress<long>? progress = null)
    {
        var root = ScanRoot.StoredPath(path);
        var drive = root is null ? null : Path.GetPathRoot(root);
        if (drive is not { Length: 3 } || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' ||
            new DriveInfo(drive).DriveType == DriveType.Network)
            throw new ArgumentException("请选择本地磁盘上的绝对目录。", nameof(path));

        var directories = new Stack<string>();
        directories.Push(root!);
        var hardLinks = new HashSet<FileAllocation.Identity>();
        long allocated = 0, logical = 0, files = 0, duplicates = 0, unreadable = 0;
        var reportClock = Stopwatch.StartNew();
        while (directories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // 从卷根向下检查。队列中的目录路径可能已落在后来替换的链接之下。
                RequireLocalDirectoryPath(directory, cancellationToken);
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reportClock.ElapsedMilliseconds >= 250)
                    {
                        progress?.Report(files);
                        reportClock.Restart();
                    }

                    var attributes = entry.Attributes;
                    if (FileAllocation.IsExcluded(attributes))
                        continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        directories.Push(entry.FullName);
                        continue;
                    }
                    if (!FileAllocation.TryRead(entry.FullName, out var file))
                    {
                        unreadable++;
                        continue;
                    }
                    if (file.HardLinkId is { } id && !hardLinks.Add(id))
                    {
                        duplicates++;
                        continue;
                    }
                    allocated += file.AllocatedBytes;
                    logical += file.LogicalBytes;
                    files++;
                }
            }
            catch (Exception ex) when (directory != root && (ex is IOException or UnauthorizedAccessException))
            {
                unreadable++;
            }
        }
        return new DirectoryAllocationResult(allocated, logical, files, duplicates, unreadable);
    }

    private static void RequireLocalDirectoryPath(string path, CancellationToken cancellationToken)
    {
        var ancestors = new Stack<string>();
        for (string? ancestor = path; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            ancestors.Push(ancestor);
        while (ancestors.TryPop(out var ancestor))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(ancestor);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException($"路径已不是目录：{ancestor}");
            if (FileAllocation.IsExcluded(attributes))
                throw new IOException($"该目录位于链接或云占位目录中：{ancestor}");
        }
    }
}
