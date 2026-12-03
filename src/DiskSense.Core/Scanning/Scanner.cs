using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Threading.Channels;
using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Scanning;

/// <summary>
/// 并行目录扫描器：多线程自顶向下遍历，目录节点聚合，不穿透 reparse point，
/// 识别云占位符，保留大文件明细与 TopN。
/// </summary>
public sealed class Scanner
{
    /// <summary>单条目录项（全量与增量共用，语义：枚举时不跳过任何属性项）。</summary>
    internal readonly record struct ScanEntry(string Name, FileAttributes Attributes, long Length, DateTime ModifiedUtc);

    public ScanResult Scan(
        string rootPath,
        ScanOptions? options = null,
        CancellationToken ct = default,
        IProgress<ScanProgress>? progress = null)
    {
        options ??= new ScanOptions();
        var displayRoot = ScanRoot.Normalize(rootPath);
        var fsRoot = PathEx.ToExtendedPath(displayRoot);

        if (!Directory.Exists(fsRoot))
            throw new DirectoryNotFoundException($"目录不存在: {displayRoot}");

        uint cluster = NativeMethods.GetClusterSize(Path.GetPathRoot(displayRoot) ?? displayRoot);

        // 创建顺序表：保证父节点先于子节点创建，供聚合趟反向迭代
        var nodes = new List<DirNode>();
        var nodesByFsPath = new ConcurrentDictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase);
        var nodesLock = new object();

        var queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });

        var topFilesBag = new ConcurrentBag<FileItem>();
        var extStats = options.KeepExtensionStats
            ? new ConcurrentDictionary<string, (long Files, long Bytes)>(StringComparer.OrdinalIgnoreCase)
            : null;

        long pending = 1;                 // 已入队/在途、尚未处理完的目录数
        long dirsScanned = 0, filesSeen = 0, bytesSeen = 0;
        long inaccessible = 0, reparseCount = 0, cloudCount = 0;
        bool cancelled = false;

        var root = new DirNode { Name = "", Path = displayRoot };
        try { root.ModifiedUtc = Directory.GetLastWriteTimeUtc(fsRoot); }
        catch (IOException) { } catch (UnauthorizedAccessException) { } // 卷根 mtime 采集失败不阻断扫描
        lock (nodesLock)
        {
            nodes.Add(root);
            nodesByFsPath[fsRoot] = root;
        }
        queue.Writer.TryWrite(fsRoot);

        var stopwatch = Stopwatch.StartNew();
        long lastReportMs = -1000; // 允许立即报告第一帧

        void Report(string? current)
        {
            if (progress is null) return;
            var now = stopwatch.ElapsedMilliseconds;
            if (now - Volatile.Read(ref lastReportMs) < 250) return;
            Volatile.Write(ref lastReportMs, now);
            progress.Report(new ScanProgress(
                Volatile.Read(ref dirsScanned),
                Volatile.Read(ref filesSeen),
                Volatile.Read(ref bytesSeen),
                current));
        }

        DirNode GetOrCreate(string parentFs, string name, DirNode parent, bool isReparse, DateTime dirModifiedUtc)
        {
            var childFs = PathEx.JoinFsPath(parentFs, name);
            var child = new DirNode
            {
                Name = name,
                Path = PathEx.ToDisplayPath(childFs),
                Parent = parent,
                IsReparsePoint = isReparse,
                ModifiedUtc = dirModifiedUtc,
            };
            var existing = nodesByFsPath.GetOrAdd(childFs, child);
            if (ReferenceEquals(existing, child))
            {
                // 单一父目录只会被一个工作线程处理，因此 Children 无并发写
                parent.Children.Add(child);
                lock (nodesLock) nodes.Add(child);
            }
            return existing;
        }

        void ProcessDir(string fsPath, DirNode node)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var (ok, entries) = EnumerateDirectory(fsPath, ct);
                if (!ok)
                {
                    node.IsInaccessible = true;
                    Interlocked.Increment(ref inaccessible);
                }
                else
                {
                    foreach (var entry in entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            bool isReparse = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                            var child = GetOrCreate(fsPath, entry.Name, node, isReparse, entry.ModifiedUtc);
                            node.DirectDirCount++;
                            if (isReparse)
                            {
                                // junction/symlink：不穿透、不重复计数
                                Interlocked.Increment(ref reparseCount);
                            }
                            else
                            {
                                Interlocked.Increment(ref pending);
                                queue.Writer.TryWrite(PathEx.JoinFsPath(fsPath, entry.Name));
                            }
                        }
                        else
                        {
                            long logical = entry.Length;
                            long alloc = RoundAlloc(logical, cluster);
                            node.DirectLogicalSize += logical;
                            node.DirectAllocatedSize += alloc;
                            node.DirectFileCount++;
                            Interlocked.Increment(ref filesSeen);
                            Interlocked.Add(ref bytesSeen, logical);

                            bool cloud = entry.Attributes.IsCloudPlaceholder();
                            if (cloud)
                            {
                                Interlocked.Increment(ref cloudCount);
                                node.HasCloudPlaceholders = true;
                            }

                            // 快照文件流水出口（默认 null = 零开销；实现须线程安全）
                            options.FileSink?.Emit(new FileRecord(
                                node, entry.Name, logical, alloc, entry.ModifiedUtc, entry.Attributes, cloud));

                            if (logical >= options.LargeFileThresholdBytes)
                            {
                                var item = new FileItem
                                {
                                    Name = entry.Name,
                                    Parent = node,
                                    LogicalSize = logical,
                                    AllocatedSize = alloc,
                                    ModifiedUtc = entry.ModifiedUtc,
                                    Attributes = entry.Attributes,
                                    IsCloudPlaceholder = cloud,
                                };
                                (node.LargeFiles ??= new List<FileItem>()).Add(item);
                                topFilesBag.Add(item);
                            }

                            if (extStats is not null)
                            {
                                var ext = ExtensionKey(entry.Name);
                                if (ext.Length > 0)
                                    extStats.AddOrUpdate(ext, (1, logical), (_, s) => (s.Files + 1, s.Bytes + logical));
                            }
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Increment(ref dirsScanned);
                // 本目录的子目录都已入队（或不再入队），此时才解除自身占位
                if (Interlocked.Decrement(ref pending) == 0)
                    queue.Writer.TryComplete();
                Report(fsPath);
            }
        }

        async Task Worker()
        {
            while (await queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (queue.Reader.TryRead(out var fsPath))
                {
                    if (nodesByFsPath.TryGetValue(fsPath, out var node))
                        ProcessDir(fsPath, node);
                }
            }
        }

        var workers = Enumerable.Range(0, options.MaxWorkers)
            .Select(_ => Task.Run(async () =>
            {
                try { await Worker().ConfigureAwait(false); }
                catch
                {
                    queue.Writer.TryComplete();
                    throw;
                }
            }, ct))
            .ToArray();

        try
        {
            Task.WaitAll(workers);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            cancelled = true;
        }

        Aggregate(nodes);

        var topFiles = topFilesBag
            .OrderByDescending(f => f.LogicalSize)
            .Take(options.TopFileCount)
            .ToList();

        return new ScanResult
        {
            RootPath = displayRoot,
            Root = root,
            Elapsed = stopwatch.Elapsed,
            Workers = options.MaxWorkers,
            ClusterSize = cluster,
            TopFiles = topFiles,
            ExtensionStats = extStats?
                .Select(kv => (kv.Key, new ExtensionStat(kv.Value.Files, kv.Value.Bytes)))
                .OrderByDescending(x => x.Item2.LogicalSize)
                .ToDictionary(x => x.Key, x => x.Item2, StringComparer.OrdinalIgnoreCase),
            ScannedDirCount = Volatile.Read(ref dirsScanned),
            InaccessibleCount = Volatile.Read(ref inaccessible),
            ReparseCount = Volatile.Read(ref reparseCount),
            CloudFileCount = Volatile.Read(ref cloudCount),
            WasCancelled = cancelled || ct.IsCancellationRequested,
        };
    }

    /// <summary>
    /// 子树聚合：nodes 按创建序排列（父先于子），反向迭代保证先算完子节点。
    /// </summary>
    private static void Aggregate(List<DirNode> nodes)
    {
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            var n = nodes[i];
            long logical = n.DirectLogicalSize;
            long alloc = n.DirectAllocatedSize;
            long files = n.DirectFileCount;
            long dirs = 0;
            foreach (var c in n.Children)
            {
                logical += c.LogicalSize;
                alloc += c.AllocatedSize;
                files += c.FileCount;
                dirs += c.DirCount + 1;
                if (c.HasCloudPlaceholders) n.HasCloudPlaceholders = true;
            }
            n.LogicalSize = logical;
            n.AllocatedSize = alloc;
            n.FileCount = files;
            n.DirCount = dirs;
        }
    }

    // ---------- 共享枚举核心（增量扫描复用，行为必须与全量逐字符一致） ----------

    /// <summary>
    /// 枚举单目录（不递归、不跳过任何属性项）。枚举失败返回 Ok=false
    /// （调用方按“不可访问”处理，与全量扫描的异常映射一致）。
    /// 注意：OperationCanceledException 不在此捕获，保持取消传播。
    /// </summary>
    internal static (bool Ok, List<ScanEntry> Entries) EnumerateDirectory(string fsPath, CancellationToken ct = default)
    {
        try
        {
            var enumOptions = new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
            };
            var entries = new List<ScanEntry>();
            foreach (var e in new FileSystemEnumerable<ScanEntry>(
                         fsPath,
                         (ref FileSystemEntry e) => new ScanEntry(
                             e.FileName.ToString(), e.Attributes, e.Length, e.LastWriteTimeUtc.UtcDateTime),
                         enumOptions))
            {
                ct.ThrowIfCancellationRequested();
                entries.Add(e);
            }
            return (true, entries);
        }
        catch (UnauthorizedAccessException) { return (false, []); }
        catch (DirectoryNotFoundException) { return (false, []); } // 扫描期间被删除：按不可访问处理
        catch (IOException) { return (false, []); }
    }

    /// <summary>逻辑大小 → 簇对齐占用。</summary>
    internal static long RoundAlloc(long logical, uint cluster)
        => (logical + cluster - 1) / cluster * cluster;

    /// <summary>扩展名归一化：小写；无扩展名返回空串（与 extStats 语义一致）。</summary>
    internal static string ExtensionKey(string name)
    {
        var ext = Path.GetExtension(name);
        return ext.Length > 0 ? ext.ToLowerInvariant() : ext;
    }
}
