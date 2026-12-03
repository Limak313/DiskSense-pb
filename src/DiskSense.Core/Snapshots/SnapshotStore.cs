using System.Globalization;
using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Scanning;
using DiskSense.Core.Utils;
using Microsoft.Data.Sqlite;

namespace DiskSense.Core.Snapshots;

/// <summary>一次保存的结果信息。Deduped=true 表示命中了近重复抑制、没有写库（SnapshotId 指向沿用的那份）。</summary>
public sealed record SnapshotSaveInfo(
    long SnapshotId,
    long DirRows,
    long TopFileRows,
    long ExtStatRows,
    long FileRecordRows,
    IReadOnlyList<long> PrunedSnapshotIds,
    bool Deduped = false,
    long? ParentSnapshotId = null,
    int DeltaDepth = 0);

/// <summary>有效文件流水行（沿差异链合并后的结果；DirPath 为所在目录快照路径）。</summary>
public sealed record SnapshotFileRecord(
    long DirId,
    string DirPath,
    string Name,
    long LogicalSize,
    long AllocatedSize,
    DateTime ModifiedUtc,
    FileAttributes Attributes,
    bool IsCloudPlaceholder,
    string? Ext);

/// <summary>快照列表行（CLI/GUI 展示用）。RootPath 为快照的扫描根路径。</summary>
public sealed record SnapshotSummary(
    long SnapshotId,
    string RootPath,
    DateTime CreatedUtc,
    string Kind,
    long TotalLogical,
    long TotalAllocated,
    long FileCount,
    long DirCount,
    bool HasExtStats,
    bool LedgerEnabled,
    long? FileRecordsCount,
    string ScannerVersion,
    int ChainDepth,
    long? BaseSnapshotId,
    long? ParentSnapshotId,
    int DeltaDepth)
{
    public SnapshotScope? Scope { get; init; }
}

/// <summary>
/// 近重复抑制策略：窗口内已有一份同卷全量、同语义版本、同采集开关、总量几乎不变时跳过写入。
/// 只给"自动保存"用（GUI 扫描完自动落库、CLI --save）；手动/显式保存不传策略，语义仍是"给什么写什么"。
/// </summary>
public sealed record SnapshotDedupePolicy(
    TimeSpan Window,
    double SizeTolerance,
    long SizeFloorBytes,
    double FileTolerance,
    long FileFloor)
{
    /// <summary>自动保存默认：10 分钟内、占用差 ≤0.1%（且有 8MiB 地板）视为"同一状态重复扫描"。</summary>
    public static SnapshotDedupePolicy Auto { get; } =
        new(TimeSpan.FromMinutes(10), 0.001, 8L << 20, 0.001, 32);
}

/// <summary>快照头写入统计源（全量与增量共用；增量时云计数后补 UPDATE）。</summary>
internal sealed record HeaderStats(
    string RootPath, uint ClusterSize, int Workers, TimeSpan Elapsed,
    long TotalLogical, long TotalAllocated, long FileCount, long DirCount,
    long ScannedDirCount, long InaccessibleCount, long ReparseCount,
    long? CloudFileCount, bool WasCancelled);

/// <summary>快照保存策略（调用方声明"这是自动保存"时用）。null = 老的"给什么写什么"语义。</summary>
public sealed record SnapshotSavePolicy(SnapshotDedupePolicy? Dedupe = null, bool RequireVolumeRoot = false)
{
    /// <summary>
    /// 自动保存默认：① 只接受卷根扫描（子目录扫描落库会按卷归组、并参与每卷保留策略，
    /// 会把整卷快照挤掉——2026-11-14 实测过）；② 10 分钟内同内容的全量重复扫描不重复写库。
    /// </summary>
    public static SnapshotSavePolicy Auto { get; } = new(SnapshotDedupePolicy.Auto, RequireVolumeRoot: true);
}

/// <summary>
/// 扫描快照库读写入口（docs/设计-SQLite快照缓存-v1.md）。
/// 保存 = 单事务原子提交（取消/异常整体回滚，不留半快照），成功后按卷 prune（默认保留 8 份）。
/// 快照是可牺牲的缓存：并发写冲突（SQLITE_BUSY）直接向上抛，由调用方决定记日志放弃；
/// 清理链路（suggest/clean）永远现场评估，绝不消费快照。
/// </summary>
public sealed class SnapshotStore
{
    public const int DefaultKeep = 8;

    /// <summary>
    /// B2 文件差异链最大深度。保留 8 份时必须能同时留下链首，
    /// 故最多 full + 7 层 delta；再深则落一份压实全量。这样连续 7 次扫描可以全部留在链上，
    /// 用于验证计划里的“7 次扫描体积小于全量 1/5”指标，见 docs/设计-快照差异链-v4.md。
    /// </summary>
    public const int MaxDeltaDepth = DefaultKeep - 1;

    private readonly string _dbPath;
    private static readonly string RootDirectoryPathSql = """
        (SELECT CASE WHEN COUNT(*) = 1 THEN MIN(d.path) END
         FROM dirs d WHERE d.snapshot_id = s.snapshot_id AND d.parent_dir_id IS NULL)
        """;

    public SnapshotStore(string? dbPath = null)
        => _dbPath = dbPath ?? SnapshotPaths.DefaultDbPath;

    public string DbPath => _dbPath;

    /// <summary>该路径本身是否就是卷根（"C:\" / "C:" 都算；"C:\Users" 不算）。</summary>
    public static bool IsVolumeRoot(string path)
    {
        try
        {
            return ScanRoot.Normalize(path).Equals(VolumeRootOf(path), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // ---------- 保存 ----------

    /// <summary>
    /// 采集当前卷的 USN 检查点（扫描开始前调用）。无管理员权限/非 NTFS 返回 null，
    /// 快照仍可照常保存，只是下次增量走 mtime 兼容模式。
    /// </summary>
    public static UsnCheckpoint? TryGetUsnCheckpoint(string rootPath)
    {
        try
        {
            var volumeRoot = VolumeRootOf(rootPath);
            using var volume = UsnVolume.TryOpen(volumeRoot);
            var state = volume?.Query();
            return state is null ? null : new UsnCheckpoint((long)state.JournalId, state.NextUsn);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 将 ScanResult 全量入库（目录树 + 大文件明细 + 扩展名统计 [+ ledger 文件流水]）。
    /// ledgerRecords 为扫描期间 IFileRecordSink 收集的流水（--ledger 时传入）。
    /// B2：若最近同根快照仍有差异链余量，file_records 只写相对它的变更行（dirs/top_files/ext 仍全量）；
    /// 接不上链或链满则落一份压实全量。policy 非 null 时按策略执行：RequireVolumeRoot 拒绝子目录落库，
    /// Dedupe 抑制窗口内的近重复全量。
    /// </summary>
    public SnapshotSaveInfo Save(ScanResult result, ScanOptions? options = null, IReadOnlyList<FileRecord>? ledgerRecords = null,
        SnapshotSavePolicy? policy = null, UsnCheckpoint? usnCheckpoint = null, CancellationToken ct = default)
    {
        try { return SaveCore(result, options, ledgerRecords, policy, usnCheckpoint, ct); }
        catch (SqliteException ex) when (WasInterrupted(ex, ct))
        {
            throw new OperationCanceledException("已取消快照保存。", ex, ct);
        }
    }

    private SnapshotSaveInfo SaveCore(ScanResult result, ScanOptions? options, IReadOnlyList<FileRecord>? ledgerRecords,
        SnapshotSavePolicy? policy, UsnCheckpoint? usnCheckpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        ct.ThrowIfCancellationRequested();
        options ??= new ScanOptions();
        SnapshotSchema.EnsureCreated(_dbPath);

        var rootPath = ScanRoot.StoredPath(result.RootPath);
        if (rootPath is null || !rootPath.Equals(ScanRoot.StoredPath(result.Root.Path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("快照的扫描根必须是与目录树一致的绝对路径");
        var volumeRoot = VolumeRootOf(rootPath);
        if (policy?.RequireVolumeRoot == true && !IsVolumeRoot(result.RootPath))
            throw new InvalidOperationException(
                $"快照只能按卷根保存：扫描根 {result.RootPath} 不是卷根（子目录扫描请勿落快照）");
        var dedupe = policy?.Dedupe;
        var stats = BuildHeaderStats(result) with { RootPath = rootPath };
        var hasExtStats = result.ExtensionStats is not null;
        bool ledgerEnabled = ledgerRecords is not null;
        var (serial, label, fsName) = NativeMethods.GetVolumeInfo(volumeRoot);
        string? serialText = serial is { } sv ? sv.ToString("X8", CultureInfo.InvariantCulture) : null;
        long totalBytes = 0, freeBytes = 0;
        try
        {
            var drive = new DriveInfo(volumeRoot);
            if (drive.IsReady)
            {
                totalBytes = drive.TotalSize;
                freeBytes = drive.AvailableFreeSpace;
            }
        }
        catch
        {
            // 容量字段可空，采集失败不阻断保存
        }

        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        EnableCancellation(conn, ct);
        long? existingVolumeId = GetVolumeId(conn, volumeRoot);
        var latest = existingVolumeId is { } existing ? FindLatestScopedSnapshot(conn, existing, rootPath, out _) : null;
        long? matchingId = latest is { } previous && previous.Scope.MatchesVolume(serialText) ? previous.Id : null;

        // 近重复抑制：只认"同卷已有的最近一份全量、语义版本与采集开关一致、总量几乎不变"这一种情况
        if (dedupe is not null && !result.WasCancelled
            && matchingId is { } dedupeId
            && TryFindDuplicate(conn, dedupeId, stats, hasExtStats, ledgerEnabled, dedupe) is { } dupId)
        {
            return new SnapshotSaveInfo(dupId, 0, 0, 0, 0, Array.Empty<long>(), Deduped: true);
        }

        // B2：能接链就只写 file_records 差异行；接不上就落全量（同时把链压平）
        var deltaParent = matchingId is { } parentCandidateId
            ? FindDeltaParent(conn, parentCandidateId, ledgerEnabled, ledgerRecords)
            : null;
        var stableDirIds = deltaParent is null ? null : ReadDirIdMap(conn, deltaParent.SnapshotId);

        using var tx = conn.BeginTransaction();

        long volumeId = UpsertVolume(conn, tx, volumeRoot, label);
        long snapshotId = InsertSnapshotHeader(
            conn, tx, volumeId, stats, options, serialText, totalBytes, freeBytes,
            hasExtStats: hasExtStats,
            ledgerEnabled: ledgerEnabled,
            ledgerCount: ledgerRecords?.Count,
            kind: "full",
            baseSnapshotId: null,
            baseCreatedUtc: null,
            chainDepth: 0,
            screenDirs: null,
            rescanDirs: null,
            fsName: fsName,
            usnCheckpoint: usnCheckpoint,
            parentId: deltaParent?.SnapshotId,
            deltaDepth: deltaParent is null ? 0 : deltaParent.DeltaDepth + 1);

        var (dirRows, topFileRows, dirIds) = WriteTree(conn, tx, snapshotId, result.Root, stableDirIds, ct: ct);

        long extStatRows = 0;
        if (result.ExtensionStats is { Count: > 0 })
        {
            using var extCmd = Cmd(conn, tx, """
                INSERT INTO ext_stats(snapshot_id, ext, files, logical_size)
                VALUES ($sid, $ext, $files, $bytes)
                """);
            var sid = P(extCmd, "$sid");
            var ext = P(extCmd, "$ext");
            var files = P(extCmd, "$files");
            var bytes = P(extCmd, "$bytes");
            sid.Value = snapshotId;

            foreach (var kv in result.ExtensionStats)
            {
                ext.Value = kv.Key;
                files.Value = kv.Value.Files;
                bytes.Value = kv.Value.LogicalSize;
                extCmd.ExecuteNonQuery();
                extStatRows++;
            }
        }

        long fileRecordRows = 0;
        if (ledgerRecords is { Count: > 0 })
            fileRecordRows = WriteFileRecords(conn, tx, snapshotId, ledgerRecords, dirIds, deltaParent?.SnapshotId, ct);

        CommitSnapshot(conn, tx, ct);

        var pruned = ct.IsCancellationRequested ? [] : PruneCore(conn, volumeId, DefaultKeep);
        return new SnapshotSaveInfo(snapshotId, dirRows, topFileRows, extStatRows, fileRecordRows, pruned,
            ParentSnapshotId: deltaParent?.SnapshotId,
            DeltaDepth: deltaParent is null ? 0 : deltaParent.DeltaDepth + 1);
    }

    // 连接不启用池。SQLite 长查询通过进度回调检查取消，避免在 UI 线程等待数据库。
    private static void EnableCancellation(SqliteConnection conn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ct.CanBeCanceled)
            SQLitePCL.raw.sqlite3_progress_handler(conn.Handle!, 1000,
                static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, ct);
    }

    private static bool WasInterrupted(SqliteException ex, CancellationToken ct)
        => ct.IsCancellationRequested && ex.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT;

    private static void CommitSnapshot(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ct.CanBeCanceled)
            SQLitePCL.raw.sqlite3_progress_handler(conn.Handle!, 0, null!, null!);
        tx.Commit();
    }

    // ---------- 列表 / 清理 ----------

    /// <summary>列出快照（可按卷根过滤），新→旧。</summary>
    public List<SnapshotSummary> List(string? volumeRoot = null)
    {
        SnapshotSchema.EnsureCreated(_dbPath);
        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        return ListCore(conn, volumeRoot);
    }

    /// <summary>按卷保留最近 keep 份快照（级联删除子表行），返回被删的 id。</summary>
    public IReadOnlyList<long> Prune(string volumeRoot, int keep = DefaultKeep)
    {
        SnapshotSchema.EnsureCreated(_dbPath);
        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        var volumeId = GetVolumeId(conn, VolumeRootOf(volumeRoot));
        return volumeId is null ? Array.Empty<long>() : PruneCore(conn, volumeId.Value, keep);
    }

    /// <summary>删除指定的单份快照（子表级联）。返回是否确实删掉了一行。</summary>
    public bool Delete(long snapshotId)
    {
        SnapshotSchema.EnsureCreated(_dbPath);
        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM snapshots WHERE snapshot_id = $id";
        cmd.Parameters.AddWithValue("$id", snapshotId);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>对库中每个卷执行保留清理。返回有删除发生的 (卷根, 被删 id 列表)。</summary>
    public IReadOnlyList<(string VolumeRoot, IReadOnlyList<long> PrunedIds)> PruneAll(int keep = DefaultKeep)
    {
        SnapshotSchema.EnsureCreated(_dbPath);
        var results = new List<(string, IReadOnlyList<long>)>();
        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        var volumes = new List<(long Id, string Root)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT volume_id, root_path FROM volumes ORDER BY volume_id";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) volumes.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        foreach (var (id, root) in volumes)
        {
            var pruned = PruneCore(conn, id, keep);
            if (pruned.Count > 0) results.Add((root, pruned));
        }
        return results;
    }

    // ---------- 载入 ----------

    /// <summary>该卷+该扫描根下最新一份快照的 id；从未保存过时 null。</summary>
    public long? GetLatestSnapshotId(string currentRootPath)
    {
        var rootPath = ScanRoot.Normalize(currentRootPath);
        var volumeRoot = VolumeRootOf(rootPath);
        SnapshotSchema.EnsureCreated(_dbPath);
        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        var volumeId = GetVolumeId(conn, volumeRoot);
        if (volumeId is null) return null;
        var latest = FindLatestScopedSnapshot(conn, volumeId.Value, rootPath, out _);
        var (serial, _, _) = NativeMethods.GetVolumeInfo(volumeRoot);
        return latest is { } candidate && candidate.Scope.MatchesVolume(serial?.ToString("X8", CultureInfo.InvariantCulture))
            ? candidate.Id : null;
    }

    /// <summary>载入最新快照；该卷从未保存过时返回 Invalid。</summary>
    public SnapshotLoad LoadLatest(string currentRootPath, SnapshotLoadPolicy? policy = null)
    {
        var latest = GetLatestSnapshotId(currentRootPath);
        return latest is null
            ? new SnapshotLoad(
                SnapshotValidity.Invalid, Array.Empty<string>(),
                new[] { $"卷 {VolumeRootOf(currentRootPath)} 没有已保存的快照" }, null)
            : Load(latest.Value, currentRootPath, policy);
    }

    /// <summary>
    /// 按 id 载入并校验。Invalid 时 Result=null；Stale 时 Result 可用但必须向用户展示原因。
    /// 校验规则见设计文档 §7：根路径/卷序列号不符=invalid；版本变化/超龄/空间漂移=stale。
    /// </summary>
    public SnapshotLoad Load(long snapshotId, string currentRootPath, SnapshotLoadPolicy? policy = null, SnapshotContext? context = null)
    {
        currentRootPath = ScanRoot.Normalize(currentRootPath);
        policy ??= SnapshotLoadPolicy.Default;
        context ??= SnapshotContext.Capture(VolumeRootOf(currentRootPath));

        try
        {
            SnapshotSchema.EnsureCreated(_dbPath);
        }
        catch (SnapshotSchemaException ex)
        {
            return new SnapshotLoad(SnapshotValidity.Invalid, Array.Empty<string>(), new[] { ex.Message }, null);
        }

        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        var header = ReadHeader(conn, snapshotId);
        if (header is null)
            return new SnapshotLoad(
                SnapshotValidity.Invalid, Array.Empty<string>(),
                new[] { $"快照不存在: #{snapshotId}" }, null);

        var invalidReasons = new List<string>();
        if (header.Scope is not { } scope)
            invalidReasons.Add($"快照 #{snapshotId} 的扫描范围未核验（保存路径：{header.RootPath}）。请重新扫描。");
        else if (!scope.MatchesPath(currentRootPath))
            invalidReasons.Add($"快照属于 {header.RootPath}，与请求的 {currentRootPath} 不符");
        if (header.Serial is { } savedSerial && context.VolumeSerial is { } currentSerial &&
            !string.Equals(savedSerial, currentSerial, StringComparison.OrdinalIgnoreCase))
            invalidReasons.Add($"卷序列号变化（快照 {savedSerial} / 当前 {currentSerial}）——盘可能已重装或克隆");
        if (invalidReasons.Count > 0)
            return new SnapshotLoad(SnapshotValidity.Invalid, Array.Empty<string>(), invalidReasons, null);

        var staleReasons = new List<string>();
        if (!string.Equals(header.ScannerVersion, context.ScannerVersion, StringComparison.OrdinalIgnoreCase))
            staleReasons.Add($"扫描器版本变化（快照 {header.ScannerVersion} / 当前 {context.ScannerVersion}）");
        var age = context.UtcNow - header.CreatedUtc;
        if (age.TotalDays > policy.MaxAgeDays)
            staleReasons.Add($"快照已 {age.TotalDays:F0} 天未更新（阈值 {policy.MaxAgeDays:F0} 天）");
        if (header.TotalBytes > 0 && header.FreeBytes is { } savedFree && context.FreeBytes is { } currentFree)
        {
            var drift = Math.Abs(currentFree - savedFree);
            if (drift > header.TotalBytes * policy.MaxFreeDriftRatio)
                staleReasons.Add($"剩余空间较保存时变化 {SizeFormat.Human(drift)}（阈值 {policy.MaxFreeDriftRatio:P0}）");
        }
        if (header.ChainDepth is { } chain && chain > policy.MaxIncrementalChainDepth)
            staleReasons.Add($"增量链深 {chain} 超过阈值 {policy.MaxIncrementalChainDepth}，建议全量扫描");
        if (header.BaseCreatedUtc is { } baseUtc && (context.UtcNow - baseUtc).TotalDays > policy.MaxIncrementalAgeDays)
            staleReasons.Add($"增量链已 {(context.UtcNow - baseUtc).TotalDays:F0} 天未回到全量，建议全量扫描");
        if (header.ParentId is not null && !TryResolveDeltaChain(conn, snapshotId, out _))
            staleReasons.Add($"文件流水差异链断裂（父快照 #{header.ParentId} 已缺失）——树仍可显示，但流水不能作为增量基底");

        var result = ReadScanResult(conn, snapshotId, header);
        return new SnapshotLoad(
            staleReasons.Count > 0 ? SnapshotValidity.Stale : SnapshotValidity.Valid,
            staleReasons, Array.Empty<string>(), result)
        {
            CreatedUtc = header.CreatedUtc,
            ScannerVersion = header.ScannerVersion,
            VolumeSerial = header.Serial,
            Kind = header.Kind,
            UsnMode = header.UsnMode,
        };
    }

    /// <summary>对比同一扫描根的两份快照，始终以创建时间（其次 ID）排序。</summary>
    public SnapshotComparison Compare(long firstId, long secondId, string rootPath)
    {
        if (firstId == secondId) throw new InvalidOperationException("请选择两份不同的快照。");
        var context = SnapshotContext.Capture(VolumeRootOf(rootPath));
        var first = Load(firstId, rootPath, context: context);
        var second = Load(secondId, rootPath, context: context);
        return new SnapshotComparison(firstId, first, secondId, second);
    }

    // ---------- 内部 ----------

    private sealed record SnapshotHeader(
        string RootPath,
        DateTime CreatedUtc,
        uint ClusterSize,
        int Workers,
        TimeSpan Elapsed,
        long FileCount,
        long DirCount,
        long ScannedDirCount,
        long InaccessibleCount,
        long ReparseCount,
        long CloudFileCount,
        bool WasCancelled,
        string ScannerVersion,
        int TopFileCount,
        string? Serial,
        long TotalBytes,
        long FreeBytes,
        bool HasExtStats,
        string Kind,
        int ChainDepth,
        DateTime? BaseCreatedUtc,
        bool LedgerEnabled,
        long FileRecordsCount,
        long? UsnJournalId = null,
        long? UsnNextUsn = null,
        long? ParentId = null,
        int DeltaDepth = 0,
        string? UsnMode = null,
        string? TreeRootPath = null)
    {
        public SnapshotScope? Scope => SnapshotScope.Read(RootPath, TreeRootPath, Serial);
    }

    private static SnapshotHeader? ReadHeader(SqliteConnection conn, long snapshotId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT root_path, created_utc, cluster_size, workers, elapsed_ms,
                   file_count, dir_count, scanned_dir_count, inaccessible_count,
                   reparse_count, cloud_file_count, was_cancelled, scanner_version,
                   top_file_count, serial_number, total_bytes, free_bytes, has_ext_stats,
                   kind, chain_depth, base_created_utc, ledger_enabled, file_records_count,
                   usn_journal_id, usn_next_usn, parent_id, delta_depth, usn_mode, {RootDirectoryPathSql}
            FROM snapshots s WHERE s.snapshot_id = $id
            """;
        cmd.Parameters.AddWithValue("$id", snapshotId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        return new SnapshotHeader(
            reader.GetString(0),
            DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            (uint)reader.GetInt64(2),
            (int)reader.GetInt64(3),
            TimeSpan.FromMilliseconds(reader.GetInt64(4)),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            reader.GetInt64(10),
            reader.GetInt64(11) != 0,
            reader.GetString(12),
            (int)reader.GetInt64(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.IsDBNull(15) ? 0 : reader.GetInt64(15),
            reader.IsDBNull(16) ? 0 : reader.GetInt64(16),
            reader.GetInt64(17) != 0,
            reader.GetString(18),
            reader.IsDBNull(19) ? 0 : (int)reader.GetInt64(19),
            reader.IsDBNull(20) ? null : DateTime.Parse(reader.GetString(20), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.GetInt64(21) != 0,
            reader.IsDBNull(22) ? 0 : reader.GetInt64(22),
            reader.IsDBNull(23) ? null : reader.GetInt64(23),
            reader.IsDBNull(24) ? null : reader.GetInt64(24),
            reader.IsDBNull(25) ? null : reader.GetInt64(25),
            reader.IsDBNull(26) ? 0 : (int)reader.GetInt64(26),
            reader.IsDBNull(27) ? null : reader.GetString(27),
            reader.IsDBNull(28) ? null : reader.GetString(28));
    }

    /// <summary>
    /// 沿 parent_id 解析差异链，返回根→目标。父行缺失/成环/超长（64 跳）返回 false。
    /// 树/明细本身每份都全量，所以链断裂只影响 file_records 的合并与增量基底资格。
    /// </summary>
    private static bool TryResolveDeltaChain(SqliteConnection conn, long snapshotId, out IReadOnlyList<long> chain)
    {
        var ids = new List<long>();
        var seen = new HashSet<long>();
        var cursor = snapshotId;
        for (var hop = 0; hop < 64; hop++)
        {
            if (!seen.Add(cursor)) break;
            ids.Add(cursor);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT parent_id FROM snapshots WHERE snapshot_id = $id";
            cmd.Parameters.AddWithValue("$id", cursor);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                chain = Array.Empty<long>();
                return false;
            }
            if (reader.IsDBNull(0))
            {
                ids.Reverse();
                chain = ids;
                return true;
            }
            cursor = reader.GetInt64(0);
        }
        chain = Array.Empty<long>();
        return false;
    }

    /// <summary>
    /// 把目标快照的有效 file_records 合并进 temp.eff_files（按 (dir_id,name) 取链上离目标最近的一行，
    /// change='del' 不出现，且只保留目标快照里仍存在的目录）。返回 false 表示链断裂。
    /// 连接断开时 temp 表自动消失，调用方无需清理。
    /// </summary>
    private static bool EnsureEffectiveFiles(SqliteConnection conn, long snapshotId)
    {
        if (!TryResolveDeltaChain(conn, snapshotId, out var chain)) return false;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TEMP TABLE IF NOT EXISTS b2_chain(sid INTEGER PRIMARY KEY, depth INTEGER NOT NULL);
                DELETE FROM b2_chain;
                """;
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO b2_chain(sid, depth) VALUES ($sid, $depth)";
            var ps = cmd.Parameters.Add("$sid", SqliteType.Integer);
            var pd = cmd.Parameters.Add("$depth", SqliteType.Integer);
            for (var i = 0; i < chain.Count; i++)
            {
                ps.Value = chain[i];
                pd.Value = (long)i;
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                DROP TABLE IF EXISTS temp.eff_files;
                CREATE TEMP TABLE eff_files(
                  dir_id INTEGER NOT NULL, name TEXT NOT NULL, size INTEGER NOT NULL,
                  allocated INTEGER NOT NULL, mtime INTEGER NOT NULL, attributes INTEGER NOT NULL,
                  is_cloud INTEGER NOT NULL, ext TEXT, PRIMARY KEY(dir_id, name)) WITHOUT ROWID;
                INSERT INTO eff_files
                SELECT dir_id, name, size, allocated, mtime, attributes, is_cloud, ext
                FROM (
                    SELECT f.dir_id, f.name, f.size, f.allocated, f.mtime, f.attributes,
                           f.is_cloud, f.ext, f.change,
                           ROW_NUMBER() OVER (PARTITION BY f.dir_id, f.name ORDER BY c.depth DESC) AS rn
                    FROM file_records f JOIN b2_chain c ON c.sid = f.snapshot_id
                ) x
                WHERE x.rn = 1 AND x.change <> 'del'
                  AND EXISTS (SELECT 1 FROM dirs d WHERE d.snapshot_id = $sid AND d.dir_id = x.dir_id);
                """;
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            cmd.ExecuteNonQuery();
        }
        return true;
    }

    /// <summary>读取沿链合并后的有效文件流水（验收/诊断用；正常载入不消费流水）。</summary>
    public IReadOnlyList<SnapshotFileRecord> ReadEffectiveFileRecords(long snapshotId)
    {
        SnapshotSchema.EnsureCreated(_dbPath);
        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        if (!EnsureEffectiveFiles(conn, snapshotId))
            throw new InvalidOperationException($"快照 #{snapshotId} 的文件流水差异链断裂，无法合并");

        var list = new List<SnapshotFileRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.dir_id, d.path, e.name, e.size, e.allocated, e.mtime, e.attributes, e.is_cloud, e.ext
            FROM eff_files e JOIN dirs d ON d.snapshot_id = $sid AND d.dir_id = e.dir_id
            ORDER BY e.dir_id, e.name
            """;
        cmd.Parameters.AddWithValue("$sid", snapshotId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SnapshotFileRecord(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetInt64(4),
                new DateTime(reader.GetInt64(5), DateTimeKind.Utc),
                (FileAttributes)reader.GetInt64(6), reader.GetInt64(7) != 0,
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }
        return list;
    }

    /// <summary>从快照行重建 ScanResult（树/明细/TopN 重放/扩展名统计/计数器）。</summary>
    private static ScanResult ReadScanResult(SqliteConnection conn, long snapshotId, SnapshotHeader header)
    {
        // 目录树：先建全部节点，再按 parent_dir_id 挂接。
        // dir_id 是跨快照稳定的 id，增量快照里父目录的 id 可能大于子目录，
        // 不能依赖 ORDER BY dir_id 的“父先于子”顺序。
        var byId = new Dictionary<long, DirNode>();
        var pendingParents = new List<(DirNode Node, long ParentId)>();
        DirNode root = null!;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT dir_id, parent_dir_id, name, path,
                       direct_logical, direct_allocated, direct_files, direct_dirs,
                       tree_logical, tree_allocated, tree_files, tree_dirs,
                       is_reparse, is_inaccessible, has_cloud, modified_utc
                FROM dirs WHERE snapshot_id = $sid ORDER BY dir_id
                """;
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var node = new DirNode
                {
                    Name = reader.GetString(2),
                    Path = reader.GetString(3),
                    DirectLogicalSize = reader.GetInt64(4),
                    DirectAllocatedSize = reader.GetInt64(5),
                    DirectFileCount = reader.GetInt64(6),
                    DirectDirCount = reader.GetInt64(7),
                    LogicalSize = reader.GetInt64(8),
                    AllocatedSize = reader.GetInt64(9),
                    FileCount = reader.GetInt64(10),
                    DirCount = reader.GetInt64(11),
                    IsReparsePoint = reader.GetInt64(12) != 0,
                    IsInaccessible = reader.GetInt64(13) != 0,
                    HasCloudPlaceholders = reader.GetInt64(14) != 0,
                    ModifiedUtc = reader.IsDBNull(15) ? null : new DateTime(reader.GetInt64(15), DateTimeKind.Utc),
                };
                var dirId = reader.GetInt64(0);
                if (reader.IsDBNull(1))
                    root = node;
                else
                    pendingParents.Add((node, reader.GetInt64(1)));
                byId[dirId] = node;
            }
        }

        if (root is null)
            throw new InvalidDataException($"快照 #{snapshotId} 缺少根目录行");
        foreach (var (node, parentId) in pendingParents)
        {
            var parent = byId.TryGetValue(parentId, out var p)
                ? p
                : throw new InvalidDataException(
                    $"快照 #{snapshotId} 的目录 {node.Path} 找不到父目录 dir_id={parentId}");
            node.Parent = parent;
            parent.Children.Add(node);
        }

        // 每目录的大文件明细
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT dir_id, name, logical_size, allocated_size, modified_utc, attributes, is_cloud_placeholder
                FROM top_files WHERE snapshot_id = $sid ORDER BY dir_id, name
                """;
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var node = byId[reader.GetInt64(0)];
                (node.LargeFiles ??= new List<FileItem>()).Add(new FileItem
                {
                    Name = reader.GetString(1),
                    Parent = node,
                    LogicalSize = reader.GetInt64(2),
                    AllocatedSize = reader.GetInt64(3),
                    ModifiedUtc = new DateTime(reader.GetInt64(4), DateTimeKind.Utc),
                    Attributes = (FileAttributes)reader.GetInt64(5),
                    IsCloudPlaceholder = reader.GetInt64(6) != 0,
                });
            }
        }

        // TopN 重放：按逻辑大小降序截断（与扫描 bag 排序同源）
        var topFiles = new List<FileItem>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT dir_id, name, logical_size, allocated_size, modified_utc, attributes, is_cloud_placeholder
                FROM top_files WHERE snapshot_id = $sid ORDER BY logical_size DESC LIMIT $n
                """;
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            cmd.Parameters.AddWithValue("$n", (long)header.TopFileCount);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                topFiles.Add(new FileItem
                {
                    Name = reader.GetString(1),
                    Parent = byId[reader.GetInt64(0)],
                    LogicalSize = reader.GetInt64(2),
                    AllocatedSize = reader.GetInt64(3),
                    ModifiedUtc = new DateTime(reader.GetInt64(4), DateTimeKind.Utc),
                    Attributes = (FileAttributes)reader.GetInt64(5),
                    IsCloudPlaceholder = reader.GetInt64(6) != 0,
                });
            }
        }

        Dictionary<string, ExtensionStat>? extStats = null;
        if (header.HasExtStats)
        {
            extStats = new Dictionary<string, ExtensionStat>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ext, files, logical_size FROM ext_stats WHERE snapshot_id = $sid";
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                extStats[reader.GetString(0)] = new ExtensionStat(reader.GetInt64(1), reader.GetInt64(2));
        }

        return new ScanResult
        {
            RootPath = header.RootPath,
            Root = root,
            Elapsed = header.Elapsed,
            Workers = header.Workers,
            ClusterSize = header.ClusterSize,
            TopFiles = topFiles,
            ExtensionStats = extStats,
            ScannedDirCount = header.ScannedDirCount,
            InaccessibleCount = header.InaccessibleCount,
            ReparseCount = header.ReparseCount,
            CloudFileCount = header.CloudFileCount,
            WasCancelled = header.WasCancelled,
        };
    }

    internal static string VolumeRootOf(string path)
    {
        var root = Path.GetPathRoot(ScanRoot.Normalize(path))!;
        return ScanRoot.Normalize(root).ToUpperInvariant();
    }

    private static (long Id, SnapshotScope Scope)? FindLatestScopedSnapshot(SqliteConnection conn, long volumeId,
        string rootPath, out bool hasUnverifiedScope)
    {
        hasUnverifiedScope = false;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.snapshot_id, s.root_path, s.serial_number, {RootDirectoryPathSql}
            FROM snapshots s WHERE s.volume_id = $volume
            ORDER BY s.created_utc DESC, s.snapshot_id DESC
            """;
        cmd.Parameters.AddWithValue("$volume", volumeId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var rawRoot = reader.GetString(1);
            var scope = SnapshotScope.Read(rawRoot, reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(2) ? null : reader.GetString(2));
            if (scope?.MatchesPath(rootPath) == true) return (reader.GetInt64(0), scope);
            if (scope is null && (string.Equals(ScanRoot.StoredPath(rawRoot), rootPath, StringComparison.OrdinalIgnoreCase) ||
                rawRoot.Equals(rootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                hasUnverifiedScope = true;
        }
        return null;
    }

    private static List<SnapshotSummary> ListCore(SqliteConnection conn, string? volumeRoot)
    {
        var sql = $"""
            SELECT s.snapshot_id, s.root_path, s.created_utc, s.kind,
                   s.total_logical, s.total_allocated, s.file_count, s.dir_count,
                   s.has_ext_stats, s.ledger_enabled, s.file_records_count, s.scanner_version,
                   s.chain_depth, s.base_snapshot_id, s.parent_id, s.delta_depth, s.serial_number, {RootDirectoryPathSql}
            FROM snapshots s JOIN volumes v ON v.volume_id = s.volume_id
            """;
        if (volumeRoot is not null) sql += " WHERE v.root_path = $root";
        sql += " ORDER BY s.created_utc DESC, s.snapshot_id DESC";

        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (volumeRoot is not null)
            cmd.Parameters.AddWithValue("$root", VolumeRootOf(volumeRoot));

        var list = new List<SnapshotSummary>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SnapshotSummary(
                reader.GetInt64(0),
                reader.GetString(1),
                DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetInt64(8) != 0,
                reader.GetInt64(9) != 0,
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.GetString(11),
                reader.IsDBNull(12) ? 0 : (int)reader.GetInt64(12),
                reader.IsDBNull(13) ? null : reader.GetInt64(13),
                reader.IsDBNull(14) ? null : reader.GetInt64(14),
                reader.IsDBNull(15) ? 0 : (int)reader.GetInt64(15))
            {
                Scope = SnapshotScope.Read(reader.GetString(1), reader.IsDBNull(17) ? null : reader.GetString(17),
                    reader.IsDBNull(16) ? null : reader.GetString(16))
            });
        }
        return list;
    }

    private static IReadOnlyList<long> PruneCore(SqliteConnection conn, long volumeId, int keep)
    {
        // B2 文件差异链：保留最近 keep 份后，还要把它们的祖先一并留下，否则子快照的流水无法合并。
        // 链深上限 MaxDeltaDepth=7 且 keep=8 时通常不额外扩；显式 keep=1 时仍会留下链首。
        var order = new List<(long Id, long? Parent)>();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = """
                SELECT snapshot_id, parent_id FROM snapshots
                WHERE volume_id = $v ORDER BY created_utc DESC, snapshot_id DESC
                """;
            sel.Parameters.AddWithValue("$v", volumeId);
            using var reader = sel.ExecuteReader();
            while (reader.Read()) order.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1)));
        }
        if (order.Count == 0) return Array.Empty<long>();

        var parents = order.ToDictionary(x => x.Id, x => x.Parent);
        var retain = new HashSet<long>(order.Take(Math.Max(1, keep)).Select(x => x.Id));
        foreach (var id in retain.ToList())
        {
            var cursor = parents[id];
            var hops = 0;
            while (cursor is { } p && hops++ < 64 && parents.TryGetValue(p, out var next))
            {
                retain.Add(p);
                cursor = next;
            }
        }

        var doomed = order.Where(x => !retain.Contains(x.Id)).Select(x => x.Id).ToList();
        if (doomed.Count == 0) return doomed;

        using var del = conn.CreateCommand();
        del.CommandText = "DELETE FROM snapshots WHERE snapshot_id = $id";
        var p2 = del.CreateParameter();
        p2.ParameterName = "$id";
        del.Parameters.Add(p2);
        foreach (var id in doomed)
        {
            p2.Value = id;
            del.ExecuteNonQuery();
        }
        return doomed;
    }

    private static long? GetVolumeId(SqliteConnection conn, string volumeRoot)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT volume_id FROM volumes WHERE root_path = $root";
        cmd.Parameters.AddWithValue("$root", volumeRoot);
        var o = cmd.ExecuteScalar();
        return o is long id ? id : null;
    }

    /// <summary>
    /// 找"可以互相顶替"的最近一份全量快照：同卷、同语义版本、同采集开关、10 分钟窗口内、总量在容差内。
    /// 命中返回其 id（调用方直接沿用、不写库）。
    /// </summary>
    private static long? TryFindDuplicate(SqliteConnection conn, long snapshotId, HeaderStats stats,
        bool hasExtStats, bool ledgerEnabled, SnapshotDedupePolicy policy)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT snapshot_id, created_utc, kind, chain_depth, total_allocated, file_count,
                   scanner_version, has_ext_stats, ledger_enabled
            FROM snapshots WHERE snapshot_id = $sid
            """;
        cmd.Parameters.AddWithValue("$sid", snapshotId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        var id = reader.GetInt64(0);
        var createdUtc = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        if (!string.Equals(reader.GetString(2), "full", StringComparison.Ordinal)) return null;
        if (reader.IsDBNull(3) || reader.GetInt64(3) != 0) return null;
        if (!string.Equals(reader.GetString(6), ScannerVersion(), StringComparison.Ordinal)) return null;
        if (reader.GetInt64(7) != (hasExtStats ? 1L : 0L)) return null;
        if (reader.GetInt64(8) != (ledgerEnabled ? 1L : 0L)) return null;

        var age = DateTime.UtcNow - createdUtc;
        if (age > policy.Window) return null;

        var oldAllocated = reader.GetInt64(4);
        var oldFiles = reader.GetInt64(5);
        var sizeTolerance = Math.Max(policy.SizeFloorBytes, (long)(Math.Abs(oldAllocated) * policy.SizeTolerance));
        var fileTolerance = Math.Max(policy.FileFloor, (long)(Math.Abs(oldFiles) * policy.FileTolerance));
        if (Math.Abs(stats.TotalAllocated - oldAllocated) > sizeTolerance) return null;
        if (Math.Abs(stats.FileCount - oldFiles) > fileTolerance) return null;
        return id;
    }

    private static long UpsertVolume(SqliteConnection conn, SqliteTransaction tx, string volumeRoot, string? label)
    {
        var existing = GetVolumeId(conn, volumeRoot);
        if (existing is not null) return existing.Value;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO volumes(root_path, label) VALUES ($root, $label)";
        cmd.Parameters.AddWithValue("$root", volumeRoot);
        cmd.Parameters.AddWithValue("$label", label);
        cmd.ExecuteNonQuery();
        return GetVolumeId(conn, volumeRoot) ?? throw new InvalidOperationException("卷记录插入失败");
    }

    /// <summary>
    /// 增量保存的 file_records：parentId 非空时只写重扫目录内相对父快照的变更行；
    /// parentId 为空（压实全量）时从父快照有效视图复制复用目录，再写重扫目录全部行。
    /// reusedMap 为 (父 dir_id → 新 dir_id) 的复用目录映射（含改名复用）。
    /// </summary>
    private static long WriteIncrementalFileRecords(SqliteConnection conn, SqliteTransaction tx, long snapshotId,
        IReadOnlyDictionary<DirNode, List<FileRecord>> rescanRecords, Dictionary<DirNode, long> dirIds,
        long baseSnapshotId, long? parentId, IReadOnlyList<(long OldId, long NewId)> reusedMap, CancellationToken ct)
    {
        ExecInTx(conn, tx, """
            DROP TABLE IF EXISTS temp.cur_files;
            CREATE TEMP TABLE cur_files(
              dir_id INTEGER NOT NULL, name TEXT NOT NULL, size INTEGER NOT NULL,
              allocated INTEGER NOT NULL, mtime INTEGER NOT NULL, attributes INTEGER NOT NULL,
              is_cloud INTEGER NOT NULL, ext TEXT, PRIMARY KEY(dir_id, name)) WITHOUT ROWID;
            DROP TABLE IF EXISTS temp.rescan_dirs;
            CREATE TEMP TABLE rescan_dirs(dir_id INTEGER PRIMARY KEY);
            """);

        using (var cmd = Cmd(conn, tx, """
            INSERT INTO cur_files(dir_id, name, size, allocated, mtime, attributes, is_cloud, ext)
            VALUES ($did, $name, $sz, $alloc, $mtime, $attr, $cloud, $ext)
            """))
        {
            var did = P(cmd, "$did");
            var name = P(cmd, "$name");
            var sz = P(cmd, "$sz");
            var alloc = P(cmd, "$alloc");
            var mtime = P(cmd, "$mtime");
            var attr = P(cmd, "$attr");
            var cloud = P(cmd, "$cloud");
            var ext = P(cmd, "$ext");
            foreach (var (node, records) in rescanRecords)
            {
                if (!dirIds.TryGetValue(node, out var dirId)) continue;
                did.Value = dirId;
                using (var mark = Cmd(conn, tx, "INSERT OR IGNORE INTO rescan_dirs(dir_id) VALUES ($id)"))
                {
                    mark.Parameters.AddWithValue("$id", dirId);
                    mark.ExecuteNonQuery();
                }
                foreach (var r in records)
                {
                    ct.ThrowIfCancellationRequested();
                    name.Value = r.Name;
                    sz.Value = r.LogicalSize;
                    alloc.Value = r.AllocatedSize;
                    mtime.Value = r.ModifiedUtc.Ticks;
                    attr.Value = (long)r.Attributes;
                    cloud.Value = r.IsCloudPlaceholder ? 1L : 0L;
                    ext.Value = Scanner.ExtensionKey(r.Name);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        long rows;
        if (parentId is null)
        {
            // 压实：复用目录从父快照有效视图复制；重扫/新目录用本次记录。重扫目录的旧行不复制。
            ExecInTx(conn, tx, "DROP TABLE IF EXISTS temp.inc2_map");
            ExecInTx(conn, tx, "CREATE TEMP TABLE inc2_map(old_id INTEGER PRIMARY KEY, new_id INTEGER NOT NULL)");
            using (var ins = Cmd(conn, tx, "INSERT OR REPLACE INTO inc2_map(old_id, new_id) VALUES ($o, $n)"))
            {
                var o = P(ins, "$o");
                var n = P(ins, "$n");
                foreach (var (oldId, newId) in reusedMap)
                {
                    o.Value = oldId;
                    n.Value = newId;
                    ins.ExecuteNonQuery();
                }
            }
            if (!EnsureEffectiveFiles(conn, baseSnapshotId))
                throw new InvalidOperationException($"增量基底 #{baseSnapshotId} 的差异链断裂");
            ExecInTx(conn, tx, $"""
                INSERT INTO file_records(snapshot_id, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, change)
                SELECT {snapshotId}, m.new_id, f.name, f.size, f.allocated, f.mtime, f.attributes, f.is_cloud, f.ext, 'keep'
                FROM eff_files f JOIN inc2_map m ON m.old_id = f.dir_id
                """);
            ExecInTx(conn, tx, "DROP TABLE IF EXISTS temp.inc2_map");
            ExecInTx(conn, tx, $"""
                INSERT INTO file_records(snapshot_id, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, change)
                SELECT {snapshotId}, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, 'keep' FROM cur_files
                """);
        }
        else
        {
            if (!EnsureEffectiveFiles(conn, parentId.Value))
                throw new InvalidOperationException($"父快照 #{parentId} 的差异链断裂");
            ExecInTx(conn, tx, $"""
                INSERT INTO file_records(snapshot_id, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, change)
                SELECT {snapshotId}, c.dir_id, c.name, c.size, c.allocated, c.mtime, c.attributes, c.is_cloud, c.ext, 'add'
                FROM cur_files c LEFT JOIN eff_files p ON p.dir_id = c.dir_id AND p.name = c.name
                WHERE p.dir_id IS NULL
                   OR p.size <> c.size OR p.allocated <> c.allocated OR p.mtime <> c.mtime
                   OR p.attributes <> c.attributes OR p.is_cloud <> c.is_cloud OR p.ext IS NOT c.ext
                """);
            ExecInTx(conn, tx, $"""
                INSERT INTO file_records(snapshot_id, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, change)
                SELECT {snapshotId}, p.dir_id, p.name, p.size, p.allocated, p.mtime, p.attributes, p.is_cloud, p.ext, 'del'
                FROM eff_files p JOIN rescan_dirs r ON r.dir_id = p.dir_id
                WHERE NOT EXISTS (SELECT 1 FROM cur_files c WHERE c.dir_id = p.dir_id AND c.name = p.name)
                """);
        }
        using (var count = conn.CreateCommand())
        {
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM file_records WHERE snapshot_id = $sid";
            count.Parameters.AddWithValue("$sid", snapshotId);
            rows = (long)count.ExecuteScalar()!;
        }
        ExecInTx(conn, tx, "DROP TABLE IF EXISTS temp.cur_files");
        ExecInTx(conn, tx, "DROP TABLE IF EXISTS temp.rescan_dirs");
        ExecInTx(conn, tx, "DROP TABLE IF EXISTS temp.eff_files");
        return rows;
    }

    private sealed record DeltaParent(long SnapshotId, int DeltaDepth);

    /// <summary>找可承接差异链的最近一份同根快照；不满足（无流水/链断/超深/语义版本不同）返回 null。</summary>
    private static DeltaParent? FindDeltaParent(SqliteConnection conn, long latestId,
        bool childLedgerEnabled, IReadOnlyList<FileRecord>? childRecords)
    {
        if (!childLedgerEnabled || childRecords is not { Count: > 0 }) return null;
        var header = ReadHeader(conn, latestId);
        if (header is null || !header.LedgerEnabled || header.FileRecordsCount <= 0) return null;
        if (!string.Equals(header.ScannerVersion, ScannerVersion(), StringComparison.OrdinalIgnoreCase)) return null;
        if (header.DeltaDepth >= MaxDeltaDepth) return null;
        if (!TryResolveDeltaChain(conn, latestId, out _)) return null;
        if (!FileRecordsComplete(conn, latestId, header.FileRecordsCount)) return null;
        return new DeltaParent(latestId, header.DeltaDepth);
    }

    private static Dictionary<string, long> ReadDirIdMap(SqliteConnection conn, long snapshotId)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path, dir_id FROM dirs WHERE snapshot_id = $sid";
        cmd.Parameters.AddWithValue("$sid", snapshotId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = r.GetInt64(1);
        return map;
    }

    /// <summary>
    /// 写目标快照的 file_records。parentId 为 null 时全量写 change='keep'；
    /// 否则只写相对父快照有效视图的变更行（add=新增/修改，del=删除），dir_id 必须已跨快照稳定。
    /// 返回实际写入的差异行数（不是有效文件总数）。
    /// </summary>
    private static long WriteFileRecords(SqliteConnection conn, SqliteTransaction tx, long snapshotId,
        IReadOnlyList<FileRecord> records, Dictionary<DirNode, long> dirIds, long? parentId, CancellationToken ct)
    {
        ExecInTx(conn, tx, """
            DROP TABLE IF EXISTS temp.cur_files;
            CREATE TEMP TABLE cur_files(
              dir_id INTEGER NOT NULL, name TEXT NOT NULL, size INTEGER NOT NULL,
              allocated INTEGER NOT NULL, mtime INTEGER NOT NULL, attributes INTEGER NOT NULL,
              is_cloud INTEGER NOT NULL, ext TEXT, PRIMARY KEY(dir_id, name)) WITHOUT ROWID;
            """);

        using (var cmd = Cmd(conn, tx, """
            INSERT INTO cur_files(dir_id, name, size, allocated, mtime, attributes, is_cloud, ext)
            VALUES ($did, $name, $sz, $alloc, $mtime, $attr, $cloud, $ext)
            """))
        {
            var did = P(cmd, "$did");
            var name = P(cmd, "$name");
            var sz = P(cmd, "$sz");
            var alloc = P(cmd, "$alloc");
            var mtime = P(cmd, "$mtime");
            var attr = P(cmd, "$attr");
            var cloud = P(cmd, "$cloud");
            var ext = P(cmd, "$ext");
            foreach (var r in records)
            {
                ct.ThrowIfCancellationRequested();
                if (!dirIds.TryGetValue(r.Dir, out var dirId)) continue;
                did.Value = dirId;
                name.Value = r.Name;
                sz.Value = r.LogicalSize;
                alloc.Value = r.AllocatedSize;
                mtime.Value = r.ModifiedUtc.Ticks;
                attr.Value = (long)r.Attributes;
                cloud.Value = r.IsCloudPlaceholder ? 1L : 0L;
                ext.Value = Scanner.ExtensionKey(r.Name);
                cmd.ExecuteNonQuery();
            }
        }

        long rows;
        if (parentId is null)
        {
            ExecInTx(conn, tx, $"""
                INSERT INTO file_records(snapshot_id, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, change)
                SELECT {snapshotId}, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, 'keep' FROM cur_files
                """);
            using var count = conn.CreateCommand();
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM cur_files";
            rows = (long)count.ExecuteScalar()!;
        }
        else
        {
            if (!EnsureEffectiveFiles(conn, parentId.Value))
                throw new InvalidOperationException($"父快照 #{parentId} 的差异链断裂");
            ExecInTx(conn, tx, $"""
                INSERT INTO file_records(snapshot_id, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, change)
                SELECT {snapshotId}, c.dir_id, c.name, c.size, c.allocated, c.mtime, c.attributes, c.is_cloud, c.ext, 'add'
                FROM cur_files c LEFT JOIN eff_files p ON p.dir_id = c.dir_id AND p.name = c.name
                WHERE p.dir_id IS NULL
                   OR p.size <> c.size OR p.allocated <> c.allocated OR p.mtime <> c.mtime
                   OR p.attributes <> c.attributes OR p.is_cloud <> c.is_cloud OR p.ext IS NOT c.ext
                """);
            ExecInTx(conn, tx, $"""
                INSERT INTO file_records(snapshot_id, dir_id, name, size, allocated, mtime, attributes, is_cloud, ext, change)
                SELECT {snapshotId}, p.dir_id, p.name, p.size, p.allocated, p.mtime, p.attributes, p.is_cloud, p.ext, 'del'
                FROM eff_files p
                WHERE NOT EXISTS (SELECT 1 FROM cur_files c WHERE c.dir_id = p.dir_id AND c.name = p.name)
                  AND EXISTS (SELECT 1 FROM dirs d WHERE d.snapshot_id = {snapshotId} AND d.dir_id = p.dir_id)
                """);
            using var count = conn.CreateCommand();
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM file_records WHERE snapshot_id = $sid";
            count.Parameters.AddWithValue("$sid", snapshotId);
            rows = (long)count.ExecuteScalar()!;
        }

        ExecInTx(conn, tx, "DROP TABLE IF EXISTS temp.cur_files");
        ExecInTx(conn, tx, "DROP TABLE IF EXISTS temp.eff_files");
        return rows;
    }

    private static long InsertSnapshotHeader(
        SqliteConnection conn, SqliteTransaction tx, long volumeId,
        HeaderStats stats, ScanOptions options, string? serial,
        long totalBytes, long freeBytes, bool hasExtStats, bool ledgerEnabled, int? ledgerCount,
        string kind, long? baseSnapshotId, DateTime? baseCreatedUtc,
        int chainDepth, int? screenDirs, int? rescanDirs, string? fsName,
        UsnCheckpoint? usnCheckpoint = null,
        long? parentId = null, int deltaDepth = 0, string? usnMode = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO snapshots(
              volume_id, created_utc, kind, root_path,
              cluster_size, workers, elapsed_ms,
              total_logical, total_allocated, file_count, dir_count,
              scanned_dir_count, inaccessible_count, reparse_count, cloud_file_count,
              was_cancelled, scanner_version, large_file_threshold, top_file_count,
              serial_number, total_bytes, free_bytes,
              has_ext_stats, ledger_enabled, file_records_count,
              base_snapshot_id, base_created_utc, chain_depth, screen_dirs, rescan_dirs, fs_name,
              usn_journal_id, usn_next_usn, parent_id, delta_depth, usn_mode)
            VALUES (
              $vid, $created, $kind, $root,
              $cluster, $workers, $elapsed,
              $tl, $ta, $fc, $dc,
              $sdc, $ic, $rp, $cf,
              $cancel, $ver, $lft, $tfc,
              $serial, $totalb, $freeb,
              $hext, $ledger, $frc,
              $base, $baseutc, $chain, $screen, $rescan, $fsname,
              $usnid, $usnnext, $parent, $ddepth, $usnmode)
            """;
        cmd.Parameters.AddWithValue("$vid", volumeId);
        cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$root", stats.RootPath);
        cmd.Parameters.AddWithValue("$cluster", (long)stats.ClusterSize);
        cmd.Parameters.AddWithValue("$workers", (long)stats.Workers);
        cmd.Parameters.AddWithValue("$elapsed", (long)stats.Elapsed.TotalMilliseconds);
        cmd.Parameters.AddWithValue("$tl", stats.TotalLogical);
        cmd.Parameters.AddWithValue("$ta", stats.TotalAllocated);
        cmd.Parameters.AddWithValue("$fc", stats.FileCount);
        cmd.Parameters.AddWithValue("$dc", stats.DirCount);
        cmd.Parameters.AddWithValue("$sdc", stats.ScannedDirCount);
        cmd.Parameters.AddWithValue("$ic", stats.InaccessibleCount);
        cmd.Parameters.AddWithValue("$rp", stats.ReparseCount);
        cmd.Parameters.AddWithValue("$cf", (object?)stats.CloudFileCount ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cancel", stats.WasCancelled ? 1L : 0L);
        cmd.Parameters.AddWithValue("$ver", ScannerVersion());
        cmd.Parameters.AddWithValue("$lft", options.LargeFileThresholdBytes);
        cmd.Parameters.AddWithValue("$tfc", (long)options.TopFileCount);
        cmd.Parameters.AddWithValue("$serial", (object?)serial ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$totalb", totalBytes > 0 ? totalBytes : DBNull.Value);
        cmd.Parameters.AddWithValue("$freeb", freeBytes > 0 ? freeBytes : DBNull.Value);
        cmd.Parameters.AddWithValue("$hext", hasExtStats ? 1L : 0L);
        cmd.Parameters.AddWithValue("$ledger", ledgerEnabled ? 1L : 0L);
        cmd.Parameters.AddWithValue("$frc", (object?)ledgerCount ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$base", (object?)baseSnapshotId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$baseutc", (object?)baseCreatedUtc?.ToString("o", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$chain", chainDepth);
        cmd.Parameters.AddWithValue("$screen", (object?)screenDirs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rescan", (object?)rescanDirs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fsname", (object?)fsName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$usnid", (object?)usnCheckpoint?.JournalId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$usnnext", (object?)usnCheckpoint?.NextUsn ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ddepth", deltaDepth);
        cmd.Parameters.AddWithValue("$usnmode", (object?)usnMode ?? DBNull.Value);

        cmd.ExecuteNonQuery();

        using var idCmd = conn.CreateCommand();
        idCmd.Transaction = tx;
        idCmd.CommandText = "SELECT last_insert_rowid()";
        return (long)idCmd.ExecuteScalar()!;
    }

    private static HeaderStats BuildHeaderStats(ScanResult result)
        => new(result.RootPath, result.ClusterSize, result.Workers, result.Elapsed,
            result.TotalLogical, result.TotalAllocated, result.TotalFiles, result.TotalDirs,
            result.ScannedDirCount, result.InaccessibleCount, result.ReparseCount,
            result.CloudFileCount, result.WasCancelled);

    /// <summary>
    /// DFS 前序写目录树与 top_files（父先于子）；返回行数与 DirNode→dir_id 映射。单事务内调用。
    /// stableByPath 非空时优先沿用父快照的 dir_id（差异链 file_records 的键要跨快照稳定）；
    /// preferredByNode 用于增量里"路径已改名但身份复用"的节点（B1 rename 快路径）。
    /// </summary>
    private static (long DirRows, long TopFileRows, Dictionary<DirNode, long> DirIds) WriteTree(
        SqliteConnection conn, SqliteTransaction tx, long snapshotId, DirNode root,
        IReadOnlyDictionary<string, long>? stableByPath = null,
        IReadOnlyDictionary<DirNode, long>? preferredByNode = null, CancellationToken ct = default)
    {
        long dirRows = 0, topFileRows = 0;
        var dirIds = new Dictionary<DirNode, long>();
        var usedIds = new HashSet<long>();
        if (stableByPath is not null) usedIds.UnionWith(stableByPath.Values);
        if (preferredByNode is not null) usedIds.UnionWith(preferredByNode.Values);
        long nextId = usedIds.Count == 0 ? 0 : usedIds.Max();
        using (var dirCmd = Cmd(conn, tx, """
                INSERT INTO dirs(snapshot_id, dir_id, parent_dir_id, name, path,
                                 direct_logical, direct_allocated, direct_files, direct_dirs,
                                 tree_logical, tree_allocated, tree_files, tree_dirs,
                                 is_reparse, is_inaccessible, has_cloud, modified_utc)
                VALUES ($sid, $id, $pid, $name, $path, $dl, $da, $df, $dd, $tl, $ta, $tf, $td, $rp, $ia, $hc, $mtime)
                """))
        {
            var sid = P(dirCmd, "$sid");
            var id = P(dirCmd, "$id");
            var pid = P(dirCmd, "$pid");
            var name = P(dirCmd, "$name");
            var path = P(dirCmd, "$path");
            var dl = P(dirCmd, "$dl");
            var da = P(dirCmd, "$da");
            var df = P(dirCmd, "$df");
            var dd = P(dirCmd, "$dd");
            var tl = P(dirCmd, "$tl");
            var ta = P(dirCmd, "$ta");
            var tf = P(dirCmd, "$tf");
            var td = P(dirCmd, "$td");
            var rp = P(dirCmd, "$rp");
            var ia = P(dirCmd, "$ia");
            var hc = P(dirCmd, "$hc");
            var mtime = P(dirCmd, "$mtime");
            sid.Value = snapshotId;

            using (var topCmd = Cmd(conn, tx, """
                    INSERT INTO top_files(snapshot_id, dir_id, name, logical_size, allocated_size,
                                          modified_utc, attributes, is_cloud_placeholder)
                    VALUES ($sid, $did, $name, $lsz, $asz, $mtime, $attr, $cloud)
                    """))
            {
                var tsid = P(topCmd, "$sid");
                var tdid = P(topCmd, "$did");
                var tname = P(topCmd, "$name");
                var tlsz = P(topCmd, "$lsz");
                var tasz = P(topCmd, "$asz");
                var tmtime = P(topCmd, "$mtime");
                var tattr = P(topCmd, "$attr");
                var tcloud = P(topCmd, "$cloud");
                tsid.Value = snapshotId;

                // DFS 前序：根先于子；每行绑参执行（单事务内，万级目录秒级）
                var stack = new Stack<(DirNode Node, long? ParentId)>();
                stack.Push((root, null));
                while (stack.TryPop(out var item))
                {
                    ct.ThrowIfCancellationRequested();
                    var (node, parentId) = item;
                    long dirId;
                    if (preferredByNode?.TryGetValue(node, out var preferred) == true)
                    {
                        dirId = preferred;
                    }
                    else if (stableByPath?.TryGetValue(node.Path, out var stable) == true)
                    {
                        dirId = stable;
                    }
                    else
                    {
                        do { dirId = ++nextId; } while (usedIds.Contains(dirId));
                    }
                    usedIds.Add(dirId);
                    dirIds[node] = dirId;

                    id.Value = dirId;
                    pid.Value = (object?)parentId ?? DBNull.Value;
                    name.Value = node.Name;
                    path.Value = node.Path;
                    dl.Value = node.DirectLogicalSize;
                    da.Value = node.DirectAllocatedSize;
                    df.Value = node.DirectFileCount;
                    dd.Value = node.DirectDirCount;
                    tl.Value = node.LogicalSize;
                    ta.Value = node.AllocatedSize;
                    tf.Value = node.FileCount;
                    td.Value = node.DirCount;
                    rp.Value = node.IsReparsePoint ? 1L : 0L;
                    ia.Value = node.IsInaccessible ? 1L : 0L;
                    hc.Value = node.HasCloudPlaceholders ? 1L : 0L;
                    mtime.Value = (object?)node.ModifiedUtc?.Ticks ?? DBNull.Value;
                    dirCmd.ExecuteNonQuery();
                    dirRows++;

                    if (node.LargeFiles is { Count: > 0 } files)
                    {
                        tdid.Value = dirId;
                        foreach (var f in files)
                        {
                            tname.Value = f.Name;
                            tlsz.Value = f.LogicalSize;
                            tasz.Value = f.AllocatedSize;
                            tmtime.Value = f.ModifiedUtc.Ticks;
                            tattr.Value = (long)f.Attributes;
                            tcloud.Value = f.IsCloudPlaceholder ? 1L : 0L;
                            topCmd.ExecuteNonQuery();
                            topFileRows++;
                        }
                    }

                    // 逆序压栈保证弹出顺序与 Children 顺序一致
                    for (int i = node.Children.Count - 1; i >= 0; i--)
                        stack.Push((node.Children[i], dirId));
                }
            }
        }

        return (dirRows, topFileRows, dirIds);
    }

    // ---------- 增量重扫（v2，设计见 docs/设计-快照增量重扫-v2.md） ----------

    /// <summary>增量重扫结果。</summary>
    public sealed record SnapshotIncrementalResult(SnapshotSaveInfo Info, ScanResult Result, string Provenance)
    {
        /// <summary>三段诊断（初筛 / 重扫复用 / 疑似跨源偏差），CLI --verbose 与排障用。</summary>
        public IncrementalDiagnostics? Diagnostics { get; init; }
    }

    /// <summary>增量诊断三段：初筛规模、重扫与复用、被容差吸收的疑似偏差；B1 追加 USN 口径。</summary>
    public sealed record IncrementalDiagnostics(
        int InitialFilterDirs,
        int RescannedDirs,
        int ReusedDirs,
        int SuspectedSkewDirs,
        double MtimeToleranceSeconds,
        string UsnMode = "off",
        int UsnRecordsRead = 0,
        int UsnChangedDirs = 0,
        int UsnForcedDirs = 0,
        int UsnRenamedDirs = 0);

    /// <summary>增量尝试的完整结果：成功带 Result，失败带可展示的回退原因（None 表示没有尝试增量）。</summary>
    public sealed record SnapshotIncrementalAttempt(
        SnapshotIncrementalResult? Result, IncrementalFallbackReason FallbackReason);

    /// <summary>
    /// 增量回退原因。每次回退都要能说清"为什么"，否则用户只会看到"扫描变慢了"。
    /// </summary>
    public enum IncrementalFallbackReason
    {
        None = 0,
        /// <summary>非 NTFS 卷：时间戳粒度不可靠，不做增量。</summary>
        NonNtfs,
        /// <summary>该卷根还没有任何快照。</summary>
        NoSnapshot,
        /// <summary>快照没有逐文件流水（旧格式/未开 CollectFileRecords）。</summary>
        MissingLedger,
        /// <summary>流水行数与声明不一致（写入中断或旧版本写入）。</summary>
        IncompleteFileRecords,
        /// <summary>枚举语义版本已变（ScanSemantics 升级），旧快照不可比。</summary>
        ScannerVersionChanged,
        /// <summary>卷序列号变化（换盘/盘符复用），旧快照不可信。</summary>
        VolumeIdentityChanged,
        /// <summary>增量链已过长，强制全量重建基底。</summary>
        ChainTooDeep,
        /// <summary>增量链起点过旧，强制全量重建基底。</summary>
        ChainTooOld,
        /// <summary>快照头缺失/无法解析。</summary>
        HeaderUnreadable,
        /// <summary>USN journal 已重建/被截断/检查点倒挂，无法取全变更集 → 全量重建。</summary>
        JournalReset,
        /// <summary>journal 积压记录超过安全上限 → 全量重建。</summary>
        TooManyJournalRecords,
        /// <summary>有 USN 记录但父目录 FRN 解析不全（删除/权限），无法保证不漏 → 全量重建。</summary>
        JournalResolutionIncomplete,
        /// <summary>历史快照的扫描范围无法核验。</summary>
        UnverifiedScanScope,
    }

    /// <summary>回退原因的用户可读文案（GUI 状态栏 / CLI --verbose 用）。</summary>
    public static string DescribeFallback(IncrementalFallbackReason reason) => reason switch
    {
        IncrementalFallbackReason.None => "",
        IncrementalFallbackReason.NonNtfs => "非 NTFS 卷，时间戳粒度不可靠",
        IncrementalFallbackReason.NoSnapshot => "该卷还没有可用快照",
        IncrementalFallbackReason.MissingLedger => "基底快照没有逐文件流水（旧格式或未开启收集）",
        IncrementalFallbackReason.IncompleteFileRecords => "基底快照的流水不完整（写入中断或旧版本写入）",
        IncrementalFallbackReason.ScannerVersionChanged => "扫描语义版本已变，旧快照不可比",
        IncrementalFallbackReason.VolumeIdentityChanged => "卷序列号不一致或无法核验",
        IncrementalFallbackReason.ChainTooDeep => "增量链过长，需要全量重建",
        IncrementalFallbackReason.ChainTooOld => "增量链起点过旧，需要全量重建",
        IncrementalFallbackReason.HeaderUnreadable => "基底快照头无法读取",
        IncrementalFallbackReason.JournalReset => "USN journal 已重建或被截断，变更集不可信",
        IncrementalFallbackReason.TooManyJournalRecords => "USN journal 积压记录过多，无法安全取全变更集",
        IncrementalFallbackReason.JournalResolutionIncomplete => "USN 记录的部分父目录无法解析，无法保证不漏目录",
        IncrementalFallbackReason.UnverifiedScanScope => "历史快照的扫描范围未核验",
        _ => "未知原因",
    };

    /// <summary>合格的增量基底（链深/链首已过闸）。Usn 检查点可为 null（旧库或普通权限采集）。</summary>
    public sealed record IncrementalBaseCandidate(
        long SnapshotId, int ChainDepth, DateTime ChainStartUtc,
        long? UsnJournalId = null, long? UsnNextUsn = null);

    /// <summary>
    /// 尝试以最近合格快照为基底做增量重扫（初筛→重扫→对账落库）。
    /// 无合格基底返回 null（调用方回退全量并提示）；取消以 OperationCanceledException 传播（零落库）。
    /// </summary>
    public SnapshotIncrementalResult? TryIncrementalRescan(
        string rootPath, ScanOptions? options = null,
        CancellationToken ct = default, IProgress<ScanProgress>? progress = null)
        => TryIncrementalRescanDetailed(rootPath, options, ct, progress).Result;

    /// <summary>同上，但把"为什么没做增量"一并带回（GUI/CLI 展示回退原因）。</summary>
    public SnapshotIncrementalAttempt TryIncrementalRescanDetailed(
        string rootPath, ScanOptions? options = null,
        CancellationToken ct = default, IProgress<ScanProgress>? progress = null)
    {
        try { return RescanCore(rootPath, options, ct, progress, forcedDirsOverride: null); }
        catch (SqliteException ex) when (WasInterrupted(ex, ct))
        {
            throw new OperationCanceledException("已取消增量扫描。", ex, ct);
        }
    }

    /// <summary>
    /// 测试注入用：跳过真实 USN 读取，用给定变更目录集强制重扫（验证并集与落库口径）。
    /// 生产路径永远经 <see cref="CollectUsnChanges"/>，不接受外部目录集合或改名映射。
    /// </summary>
    internal SnapshotIncrementalAttempt RescanCore(
        string rootPath, ScanOptions? options, CancellationToken ct,
        IProgress<ScanProgress>? progress, IReadOnlySet<string>? forcedDirsOverride,
        IDirectoryRenameMap? directoryRenamesOverride = null)
    {
        ct.ThrowIfCancellationRequested();
        options ??= new ScanOptions();
        rootPath = ScanRoot.Normalize(rootPath);
        var baseInfo = ProbeIncrementalBase(rootPath, out var fallback, ct);
        if (baseInfo is null)
            return new SnapshotIncrementalAttempt(null,
                fallback == IncrementalFallbackReason.None ? IncrementalFallbackReason.NoSnapshot : fallback);

        SnapshotSchema.EnsureCreated(_dbPath);
        ReuseContext reuse;
        using (var conn = SnapshotSchema.OpenConnection(_dbPath))
        {
            EnableCancellation(conn, ct);
            reuse = new ReuseContext(conn, baseInfo.SnapshotId, baseInfo.ChainStartUtc, ct);
        }

        // USN 变更集：与 mtime 初筛取并集；拿不到就退回纯 mtime 兼容模式（不阻断增量）。
        // 注入路径（仅测试）不读真实 journal：基底检查点可能是测试构造的假值，
        // 在 journal 可读的机器上会撞 JournalReset，让用例结果随权限漂移。
        var usn = forcedDirsOverride is not null
            ? new UsnChanges("exact", null, forcedDirsOverride, 0, forcedDirsOverride.Count,
                baseInfo.UsnJournalId is { } jid && baseInfo.UsnNextUsn is { } next
                    ? new UsnCheckpoint(jid, next) : null,
                null, directoryRenamesOverride)
            : CollectUsnChanges(rootPath, baseInfo, ct);
        if (usn.Fatal is { } fatal)
            return new SnapshotIncrementalAttempt(null, fatal);

        IncrementalScanOutcome outcome;
        try
        {
            outcome = IncrementalScan.Scan(rootPath, reuse, options, ct, progress, usn.ForcedDirs, usn.RenamedDirs);
        }
        catch (InvalidDataException)
        {
            return new SnapshotIncrementalAttempt(null, IncrementalFallbackReason.UnverifiedScanScope);
        }
        var saved = SaveIncremental(outcome, baseInfo.SnapshotId, baseInfo.ChainStartUtc,
            rootPath, options, ct, usn.Checkpoint, reuse.GetDirectories(), usn.Mode);
        if (saved is not { } incremental)
            return new SnapshotIncrementalAttempt(null, IncrementalFallbackReason.VolumeIdentityChanged);
        var (info, result) = incremental;
        var tolMs = outcome.MtimeToleranceSeconds * 1000;
        var usnText = usn.Mode == "exact"
            ? $"USN 精确（{usn.RecordsRead} 条日志 → {usn.ChangedDirs} 目录，强制重扫 {outcome.UsnForcedDirs}"
              + (outcome.UsnRenamedDirs > 0 ? $"，改名复用 {outcome.UsnRenamedDirs} 棵子树" : "")
              + "）"
            : $"mtime 兼容（USN 不可用：{usn.CompatReason}）";
        var resultRecord = new SnapshotIncrementalResult(info, result,
            $"基于 #{baseInfo.SnapshotId}（链深 {baseInfo.ChainDepth}），初筛 {outcome.ScreenedDirs} 目录" +
            $"（容差 {tolMs:F0}ms，吸收疑似偏差 {outcome.SuspectedSkewDirs}），重扫 {outcome.RescannedDirs} 变更目录；{usnText}")
        {
            Diagnostics = new IncrementalDiagnostics(
                outcome.InitialFilterDirs, outcome.RescannedDirs, outcome.ReusedDirs,
                outcome.SuspectedSkewDirs, outcome.MtimeToleranceSeconds,
                usn.Mode, usn.RecordsRead, usn.ChangedDirs, outcome.UsnForcedDirs,
                outcome.UsnRenamedDirs),
        };
        return new SnapshotIncrementalAttempt(resultRecord, IncrementalFallbackReason.None);
    }

    /// <summary>本次增量拿到的 USN 变更集（Mode=exact 时 ForcedDirs 非空集；Fatal 非空表示必须回退全量）。</summary>
    private sealed record UsnChanges(
        string Mode, string? CompatReason, IReadOnlySet<string> ForcedDirs,
        int RecordsRead, int ChangedDirs, UsnCheckpoint? Checkpoint,
        IncrementalFallbackReason? Fatal,
        IDirectoryRenameMap? RenamedDirs = null);

    /// <summary>
    /// 从基底检查点读 journal 变更，把命中的父目录 FRN 解析为目录路径（只读 journal）。
    /// 宁可回退全量也不接受"解析不全"：漏一个目录就可能永久沿用旧尺寸。
    /// </summary>
    private UsnChanges CollectUsnChanges(string rootPath, IncrementalBaseCandidate baseInfo, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (baseInfo.UsnJournalId is not { } journalId || baseInfo.UsnNextUsn is not { } startUsn)
            return new UsnChanges("compat", "基底快照没有 USN 检查点（未以管理员扫描过）", empty, 0, 0, null, null);

        var volumeRoot = VolumeRootOf(rootPath);
        using var volume = UsnVolume.TryOpen(volumeRoot);
        if (volume is null)
            return new UsnChanges("compat", "无法打开卷句柄（需要管理员权限）", empty, 0, 0, new UsnCheckpoint(journalId, startUsn), null);

        var state = volume.Query();
        if (state is null)
            return new UsnChanges("compat", "查询 USN journal 失败（权限或文件系统不支持）", empty, 0, 0, new UsnCheckpoint(journalId, startUsn), null);

        var read = volume.Read(startUsn, journalId);
        switch (read.Status)
        {
            case UsnReadStatus.JournalReset:
                return new UsnChanges("exact", null, empty, 0, 0, null,
                    IncrementalFallbackReason.JournalReset);
            case UsnReadStatus.TooManyRecords:
                return new UsnChanges("exact", null, empty, 0, 0, null,
                    IncrementalFallbackReason.TooManyJournalRecords);
            case UsnReadStatus.Ok:
                break;
            default:
                return new UsnChanges("compat", read.Error ?? "读取 USN journal 失败", empty, 0, 0, new UsnCheckpoint(journalId, startUsn), null);
        }

        var checkpoint = new UsnCheckpoint((long)state.JournalId, state.NextUsn);
        if (read.Records.Count == 0)
            return new UsnChanges("exact", null, empty, 0, 0, checkpoint, null);

        // 按父 FRN 去重后再解析路径（一个目录里改 1000 个文件只解析一次）。
        // 改名记录的新旧父目录也在其中：两级父 FRN 都要解析，才能还原旧/新完整路径。
        var parents = new HashSet<ulong>();
        foreach (var r in read.Records)
            if (r.ParentFileReferenceNumber != 0)
                parents.Add(r.ParentFileReferenceNumber);

        var pathCache = new Dictionary<ulong, string?>();
        var resolved = new Dictionary<ulong, string>();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int unresolved = 0;
        foreach (var parent in parents)
        {
            ct.ThrowIfCancellationRequested();
            if (!pathCache.TryGetValue(parent, out var path))
            {
                path = volume.ResolvePath(parent);
                pathCache[parent] = path;
            }
            if (path is null)
            {
                unresolved++;
                continue;
            }
            resolved[parent] = path;
            if (!PathEx.IsUnderOrEqual(path, rootPath))
                continue; // 快照根是子目录时，卷上其它位置的变更无关
            dirs.Add(path.TrimEnd('\\'));
        }

        if (unresolved > 0)
            return new UsnChanges("exact", null, empty, read.Records.Count, 0, null,
                IncrementalFallbackReason.JournalResolutionIncomplete);

        // 目录改名（RENAME_OLD/NEW 配对）：只做“路径搬迁、不重算子树”的快路径。
        // 父 FRN 解析不全已在上面直接回退全量，所以这里拿到的映射没有“半条路径”。
        var renames = UsnDirectoryRenames.Build(read.Records, resolved, rootPath);

        return new UsnChanges("exact", null, dirs, read.Records.Count, dirs.Count, checkpoint, null, renames);
    }

    /// <summary>
    /// 增量基底资格闸：只考虑扫描根已核验的最新一份快照（避免旧基底横向分叉使链深上限失效），
    /// 不合格即 null（调用方回退全量）；fs 非 NTFS 直接无基底。
    /// </summary>
    public IncrementalBaseCandidate? GetLatestIncrementalBase(string currentRootPath)
        => ProbeIncrementalBase(currentRootPath, out _);

    /// <summary>同 <see cref="GetLatestIncrementalBase"/>，并给出不合格的具体原因（诊断用）。</summary>
    internal IncrementalBaseCandidate? ProbeIncrementalBase(string currentRootPath,
        out IncrementalFallbackReason reason, CancellationToken ct = default)
    {
        reason = IncrementalFallbackReason.None;
        currentRootPath = ScanRoot.Normalize(currentRootPath);
        SnapshotSchema.EnsureCreated(_dbPath);
        var volumeRoot = VolumeRootOf(currentRootPath);
        var (serial, _, fsName) = NativeMethods.GetVolumeInfo(volumeRoot);
        if (!string.Equals(fsName, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            reason = IncrementalFallbackReason.NonNtfs;
            return null; // B6：非 NTFS 时间戳粒度不可靠
        }
        var serialText = serial is { } sv ? sv.ToString("X8", CultureInfo.InvariantCulture) : null;
        var currentVersion = ScannerVersion();
        var policy = SnapshotLoadPolicy.Default;

        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        EnableCancellation(conn, ct);
        var volumeId = GetVolumeId(conn, volumeRoot);
        bool hasUnverifiedScope = false;
        var latest = volumeId is { } id
            ? FindLatestScopedSnapshot(conn, id, currentRootPath, out hasUnverifiedScope) : null;
        if (latest is not { } candidate)
        {
            reason = hasUnverifiedScope ? IncrementalFallbackReason.UnverifiedScanScope : IncrementalFallbackReason.NoSnapshot;
            return null;
        }

        var header = ReadHeader(conn, candidate.Id);
        if (header is null)
        {
            reason = IncrementalFallbackReason.HeaderUnreadable;
            return null;
        }
        if (!header.LedgerEnabled)
        {
            reason = IncrementalFallbackReason.MissingLedger;                        // 闸 1a：无流水
            return null;
        }
        if (!string.Equals(header.ScannerVersion, currentVersion, StringComparison.OrdinalIgnoreCase))
        {
            reason = IncrementalFallbackReason.ScannerVersionChanged;                // 闸 3：枚举语义可能变化
            return null;
        }
        if (header.Scope is not { } scope || !scope.MatchesPath(currentRootPath))
        {
            reason = IncrementalFallbackReason.UnverifiedScanScope;
            return null;
        }
        if (!scope.MatchesVolume(serialText))
        {
            reason = IncrementalFallbackReason.VolumeIdentityChanged;                // 闸 2b：卷身份变化
            return null;
        }
        if (!FileRecordsComplete(conn, candidate.Id, header.FileRecordsCount))
        {
            reason = IncrementalFallbackReason.IncompleteFileRecords;
            return null;
        }
        var (depth, chainStart) = WalkChain(conn, candidate.Id);
        if (depth >= policy.MaxIncrementalChainDepth)
        {
            reason = IncrementalFallbackReason.ChainTooDeep;                         // 闸 4a：强制全量
            return null;
        }
        if ((DateTime.UtcNow - chainStart).TotalDays > policy.MaxIncrementalAgeDays)
        {
            reason = IncrementalFallbackReason.ChainTooOld;                          // 闸 4b
            return null;
        }
        return new IncrementalBaseCandidate(candidate.Id, depth, chainStart,
            header.UsnJournalId, header.UsnNextUsn);
    }

    /// <summary>闸 1b：有效 file_records 行数与声明一致且无 ext NULL 行（v2 写入标识）。</summary>
    private static bool FileRecordsComplete(SqliteConnection conn, long snapshotId, long declaredCount)
    {
        if (declaredCount <= 0) return false;
        if (!EnsureEffectiveFiles(conn, snapshotId)) return false;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), SUM(CASE WHEN ext IS NULL THEN 1 ELSE 0 END)
            FROM eff_files
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return false;
        return r.GetInt64(0) == declaredCount && r.GetInt64(1) == 0;
    }

    /// <summary>取快照的链深与链首时间。base_created_utc 在落库时即存链首时间，直接读行；full 返回 (0, 自身创建时间)。带环保护退化。</summary>
    private static (int Depth, DateTime StartUtc) WalkChain(SqliteConnection conn, long snapshotId)
    {
        var h = ReadHeader(conn, snapshotId);
        if (h is null) return (0, DateTime.UtcNow);
        if (h.Kind == "full" || h.BaseCreatedUtc is null) return (0, h.CreatedUtc);
        return (h.ChainDepth, h.BaseCreatedUtc.Value);
    }

    /// <summary>基底复用数据装载器：一次连接读 dirs/云标记/top_files，供 IncrementalScan 查询。</summary>
    private sealed class ReuseContext : IDirReuseSource
    {
        private readonly List<DirReuseInfo> _dirs = [];
        private readonly Dictionary<long, DirReuseData> _data = [];

        public ReuseContext(SqliteConnection conn, long baseId, DateTime baseCreatedUtc, CancellationToken ct)
        {
            BaseSnapshotId = baseId;
            BaseCreatedUtc = baseCreatedUtc;
            if (!EnsureEffectiveFiles(conn, baseId))
                throw new InvalidOperationException($"增量基底 #{baseId} 的文件流水差异链断裂");

            var cloudByDir = new Dictionary<long, bool>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT dir_id, MAX(is_cloud) FROM eff_files GROUP BY dir_id";
                using var r = cmd.ExecuteReader();
                while (r.Read()) cloudByDir[r.GetInt64(0)] = r.GetInt64(1) != 0;
            }

            var largeByDir = new Dictionary<long, List<ReuseFile>>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT dir_id, name, logical_size, allocated_size, modified_utc, attributes, is_cloud_placeholder
                    FROM top_files WHERE snapshot_id = $s ORDER BY dir_id, logical_size DESC
                    """;
                cmd.Parameters.AddWithValue("$s", baseId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var list = largeByDir.TryGetValue(r.GetInt64(0), out var l) ? l : largeByDir[r.GetInt64(0)] = [];
                    list.Add(new ReuseFile(
                        r.GetString(1), r.GetInt64(2), r.GetInt64(3),
                        new DateTime(r.GetInt64(4), DateTimeKind.Utc),
                        (FileAttributes)r.GetInt64(5), r.GetInt64(6) != 0));
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT dir_id, parent_dir_id, name, path,
                           direct_logical, direct_allocated, direct_files, direct_dirs,
                           is_reparse, is_inaccessible, modified_utc
                    FROM dirs WHERE snapshot_id = $s ORDER BY dir_id
                    """;
                cmd.Parameters.AddWithValue("$s", baseId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var dirId = r.GetInt64(0);
                    _dirs.Add(new DirReuseInfo(
                        dirId,
                        r.IsDBNull(1) ? null : r.GetInt64(1),
                        r.GetString(3),
                        r.IsDBNull(10) ? null : new DateTime(r.GetInt64(10), DateTimeKind.Utc),
                        r.GetInt64(9) != 0,
                        r.GetInt64(8) != 0));
                    _data[dirId] = new DirReuseData(
                        r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7),
                        cloudByDir.TryGetValue(dirId, out var c) && c,
                        largeByDir.TryGetValue(dirId, out var l) ? l : []);
                }
            }
        }

        public long BaseSnapshotId { get; }

        public DateTime BaseCreatedUtc { get; }

        public IReadOnlyList<DirReuseInfo> GetDirectories() => _dirs;

        public DirReuseData? GetReuseData(long dirId) => _data.TryGetValue(dirId, out var d) ? d : null;
    }

    /// <summary>增量对账落库：树行照常写；未变更目录 file_records 经映射表批量复制；ext_stats/TopN/云计数 SQL 派生。单事务。</summary>
    private (SnapshotSaveInfo Info, ScanResult Result)? SaveIncremental(
        IncrementalScanOutcome outcome, long baseSnapshotId, DateTime baseChainStartUtc,
        string rootPath, ScanOptions options, CancellationToken ct, UsnCheckpoint? usnCheckpoint,
        IReadOnlyList<DirReuseInfo>? baseDirs, string usnMode)
    {
        ct.ThrowIfCancellationRequested();
        SnapshotSchema.EnsureCreated(_dbPath);
        var volumeRoot = VolumeRootOf(rootPath);
        var (serial, label, fsName) = NativeMethods.GetVolumeInfo(volumeRoot);
        string? serialText = serial is { } sv ? sv.ToString("X8", CultureInfo.InvariantCulture) : null;
        uint cluster = NativeMethods.GetClusterSize(volumeRoot);
        long totalBytes = 0, freeBytes = 0;
        try
        {
            var drive = new DriveInfo(volumeRoot);
            if (drive.IsReady)
            {
                totalBytes = drive.TotalSize;
                freeBytes = drive.AvailableFreeSpace;
            }
        }
        catch
        {
            // 容量字段可空
        }

        using var conn = SnapshotSchema.OpenConnection(_dbPath);
        EnableCancellation(conn, ct);

        // B2：base 还能接链就存差异行；否则本次落一份压实全量（file_records 仍从 base 有效视图复制）
        var baseHeader = ReadHeader(conn, baseSnapshotId);
        if (baseHeader?.Scope?.Matches(new SnapshotScope(rootPath, serialText)) != true) return null;
        bool canChain = baseHeader is { LedgerEnabled: true, FileRecordsCount: > 0 }
            && baseHeader.DeltaDepth < MaxDeltaDepth
            && FileRecordsComplete(conn, baseSnapshotId, baseHeader.FileRecordsCount);
        long? deltaParentId = canChain ? baseSnapshotId : null;
        int deltaDepth = canChain ? baseHeader!.DeltaDepth + 1 : 0;

        var stableDirIds = baseDirs is null
            ? null
            : baseDirs.ToDictionary(d => d.Path, d => d.DirId, StringComparer.OrdinalIgnoreCase);
        var preferredDirIds = outcome.ReusedBaseDirIds;

        using var tx = conn.BeginTransaction();

        long volumeId = UpsertVolume(conn, tx, volumeRoot, label);
        var (baseChainDepth, _) = WalkChain(conn, baseSnapshotId);
        var root = outcome.Root;
        long snapshotId = InsertSnapshotHeader(
            conn, tx, volumeId,
            new HeaderStats(root.Path, cluster, outcome.Workers, outcome.Elapsed,
                root.LogicalSize, root.AllocatedSize, root.FileCount, root.DirCount,
                outcome.ScannedDirCount, outcome.InaccessibleCount, outcome.ReparseCount,
                CloudFileCount: null, WasCancelled: false),
            options, serialText, totalBytes, freeBytes,
            hasExtStats: true,
            ledgerEnabled: true,
            ledgerCount: null,
            kind: "incremental",
            baseSnapshotId: baseSnapshotId,
            baseCreatedUtc: baseChainStartUtc,
            chainDepth: baseChainDepth + 1,
            screenDirs: outcome.ScreenedDirs,
            rescanDirs: outcome.RescannedDirs,
            fsName: fsName,
            usnCheckpoint: usnCheckpoint,
            parentId: deltaParentId,
            deltaDepth: deltaDepth,
            usnMode: usnMode);

        var (dirRows, topFileRows, dirIds) = WriteTree(conn, tx, snapshotId, root, stableDirIds, preferredDirIds, ct);

        var reusedMap = new List<(long OldId, long NewId)>();
        foreach (var (node, baseDirId) in outcome.ReusedBaseDirIds)
        {
            if (dirIds.TryGetValue(node, out var newId)) reusedMap.Add((baseDirId, newId));
        }
        long fileRecordRows = WriteIncrementalFileRecords(
            conn, tx, snapshotId, outcome.RescanRecords, dirIds, baseSnapshotId, deltaParentId, reusedMap, ct);

        // ext_stats / 云计数 / 声明行数统一从"沿链合并后的有效流水"派生（差异行本身不是全量）
        if (!EnsureEffectiveFiles(conn, snapshotId))
            throw new InvalidOperationException($"快照 #{snapshotId} 的差异链在保存后无法合并");
        ExecInTx(conn, tx, $"DELETE FROM ext_stats WHERE snapshot_id = {snapshotId}");
        ExecInTx(conn, tx, $"""
            INSERT INTO ext_stats(snapshot_id, ext, files, logical_size)
            SELECT {snapshotId}, ext, COUNT(*), SUM(size)
            FROM eff_files WHERE ext IS NOT NULL AND ext <> ''
            GROUP BY ext
            """);
        ExecInTx(conn, tx, $"""
            UPDATE snapshots SET
              cloud_file_count = (SELECT COALESCE(SUM(is_cloud), 0) FROM eff_files),
              file_records_count = (SELECT COUNT(*) FROM eff_files)
            WHERE snapshot_id = {snapshotId}
            """);

        CommitSnapshot(conn, tx, ct);

        var pruned = ct.IsCancellationRequested ? [] : PruneCore(conn, volumeId, DefaultKeep);

        // 派生回读：供 GUI/CLI 展示的 ScanResult（TopN 与 ext 与库内行严格一致）
        var nodeByNewId = dirIds.ToDictionary(kv => kv.Value, kv => kv.Key);
        var topFiles = new List<FileItem>();
        long cloudCount;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT dir_id, name, logical_size, allocated_size, modified_utc, attributes, is_cloud_placeholder
                FROM top_files WHERE snapshot_id = $sid ORDER BY logical_size DESC LIMIT $n
                """;
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            cmd.Parameters.AddWithValue("$n", (long)options.TopFileCount);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var node = nodeByNewId[r.GetInt64(0)];
                topFiles.Add(new FileItem
                {
                    Name = r.GetString(1),
                    Parent = node,
                    LogicalSize = r.GetInt64(2),
                    AllocatedSize = r.GetInt64(3),
                    ModifiedUtc = new DateTime(r.GetInt64(4), DateTimeKind.Utc),
                    Attributes = (FileAttributes)r.GetInt64(5),
                    IsCloudPlaceholder = r.GetInt64(6) != 0,
                });
            }
        }

        var extStats = new Dictionary<string, ExtensionStat>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT ext, files, logical_size FROM ext_stats WHERE snapshot_id = $sid";
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) extStats[r.GetString(0)] = new ExtensionStat(r.GetInt64(1), r.GetInt64(2));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*), (SELECT cloud_file_count FROM snapshots WHERE snapshot_id = $sid) FROM file_records WHERE snapshot_id = $sid";
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            using var r = cmd.ExecuteReader();
            r.Read();
            fileRecordRows = r.GetInt64(0);
            cloudCount = r.IsDBNull(1) ? 0 : r.GetInt64(1);
        }
        long extStatRows;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM ext_stats WHERE snapshot_id = $sid";
            cmd.Parameters.AddWithValue("$sid", snapshotId);
            extStatRows = (long)cmd.ExecuteScalar()!;
        }

        var result = new ScanResult
        {
            RootPath = root.Path,
            Root = root,
            Elapsed = outcome.Elapsed,
            Workers = outcome.Workers,
            ClusterSize = cluster,
            TopFiles = topFiles,
            ExtensionStats = extStats,
            ScannedDirCount = outcome.ScannedDirCount,
            InaccessibleCount = outcome.InaccessibleCount,
            ReparseCount = outcome.ReparseCount,
            CloudFileCount = cloudCount,
            WasCancelled = false,
        };
        var info = new SnapshotSaveInfo(snapshotId, dirRows, topFileRows, extStatRows, fileRecordRows, pruned,
            ParentSnapshotId: deltaParentId, DeltaDepth: deltaDepth);
        return (info, result);
    }

    private static void ExecInTx(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string ScannerVersion() => ScanSemantics.Current;

    private static SqliteCommand Cmd(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        var c = conn.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        return c;
    }

    private static SqliteParameter P(SqliteCommand c, string name)
    {
        var p = c.CreateParameter();
        p.ParameterName = name;
        c.Parameters.Add(p);
        return p;
    }
}
