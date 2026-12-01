using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using System.Text;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// B1（MFT/USN 增量 v3）验收：USN_RECORD_V2 解析、非管理员降级、检查点落库，
/// 以及"文件内容变大但不推父目录 mtime"这个 v2 漏扫场景被 USN 变更集补上。
/// 真实 journal 读取需要管理员；普通权限下只断言降级路径不抛异常。
/// </summary>
public class SnapshotUsnTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbDir;

    public SnapshotUsnTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "disksense-usn-" + Guid.NewGuid().ToString("N"));
        _dbDir = Path.Combine(Path.GetTempPath(), "disksense-usn-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_dbDir);
    }

    public void Dispose()
    {
        TestTrees.TryDeleteTree(_root);
        TestTrees.TryDeleteTree(_dbDir);
    }

    private string DbPath => Path.Combine(_dbDir, "snapshots.db");

    // ---------- USN_RECORD_V2 解析 ----------

    [Fact]
    public void ParseV2_Reads_Frn_Parent_Reason_And_Name()
    {
        var buf = BuildV2Record(frn: 0x1122334455667788, parent: 0x99AABBCC, reason: 0x80000002, name: "报告.docx");

        Assert.True(UsnVolume.TryParseV2(buf, 0, buf.Length, out var rec));
        Assert.Equal(0x1122334455667788UL, rec.FileReferenceNumber);
        Assert.Equal(0x99AABBCCUL, rec.ParentFileReferenceNumber);
        Assert.Equal(0x80000002u, rec.Reason);
        Assert.Equal("报告.docx", rec.FileName);
        Assert.Equal(60 + 14, buf.Length); // 头 60 + 7 个 UTF-16 字符（报告.docx）
    }

    [Fact]
    public void ParseV2_Skips_NonV2_And_Malformed()
    {
        var v3 = BuildV2Record(1, 2, 3, "x");
        BitConverter.GetBytes((ushort)3).CopyTo(v3, 4); // 改成 V3（ReFS）→ 跳过

        Assert.False(UsnVolume.TryParseV2(v3, 0, v3.Length, out _));
        Assert.False(UsnVolume.TryParseV2(v3, 0, 10, out _));          // 长度不足
        Assert.False(UsnVolume.TryParseV2(new byte[4], 0, 4, out _));  // 空
    }

    [Fact]
    public void DevicePath_Only_For_Local_Drive()
    {
        Assert.Equal(@"\\.\C:", UsnVolume.ToDevicePath(@"C:\"));
        Assert.Equal(@"\\.\D:", UsnVolume.ToDevicePath("D:"));
        Assert.Null(UsnVolume.ToDevicePath(@"\\server\share\"));
        Assert.Null(UsnVolume.ToDevicePath(@"C:\Users"));
    }

    [Fact]
    public void Journal_Access_Without_Admin_Degrades_Without_Throwing()
    {
        // 普通权限下 TryOpen 可能拿到句柄但 Query 失败（ERROR_ACCESS_DENIED），也可能直接失败。
        // 两种情况都必须是"返回空/状态可解释"，绝不允许异常冒泡打断扫描。
        using var volume = UsnVolume.TryOpen(@"C:\");
        if (volume is null) return;
        var state = volume.Query();
        if (state is null) return;
        var read = volume.Read(state.NextUsn, (long)state.JournalId);
        Assert.Equal(UsnReadStatus.Ok, read.Status); // 起点=NextUsn 时必然是空集
        Assert.Empty(read.Records);
    }

    // ---------- 检查点落库 ----------

    [Fact]
    public void Save_Persists_UsnCheckpoint_And_Probe_Reads_It_Back()
    {
        File.WriteAllBytes(Path.Combine(_root, "a.bin"), new byte[10]);
        var records = new List<FileRecord>();
        var options = new ScanOptions { FileSink = new FileRecordBuffer(records), LargeFileThresholdBytes = 1 };
        var result = new Scanner().Scan(_root, options);

        var store = new SnapshotStore(DbPath);
        var checkpoint = new UsnCheckpoint(0x1122334455667788, 424242);
        store.Save(result, options, records, usnCheckpoint: checkpoint);

        var probe = store.GetLatestIncrementalBase(_root);
        Assert.NotNull(probe);
        Assert.Equal(checkpoint.JournalId, probe.UsnJournalId);
        Assert.Equal(checkpoint.NextUsn, probe.UsnNextUsn);

        using var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT usn_journal_id, usn_next_usn FROM snapshots WHERE snapshot_id = 1";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(checkpoint.JournalId, r.GetInt64(0));
        Assert.Equal(checkpoint.NextUsn, r.GetInt64(1));
    }

    // ---------- 并集：USN 命中补上 mtime 看不见的内容变更 ----------

    [Fact]
    public void Usn_Forced_Dir_Rescan_Catches_Content_Growth_That_Mtime_Misses()
    {
        var dir = Path.Combine(_root, "data");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "payload.bin");
        File.WriteAllBytes(file, new byte[100]);

        var records = new List<FileRecord>();
        var options = new ScanOptions { FileSink = new FileRecordBuffer(records), LargeFileThresholdBytes = 1 };
        var store = new SnapshotStore(DbPath);
        store.Save(new Scanner().Scan(_root, options), options, records, usnCheckpoint: new UsnCheckpoint(42, 1000));

        // 只改文件内容（尺寸 100 → 300）。NTFS 不更新父目录 mtime，v2 会按复用保留旧尺寸。
        var dirMtime = Directory.GetLastWriteTimeUtc(dir);
        File.WriteAllBytes(file, new byte[300]);
        Directory.SetLastWriteTimeUtc(dir, dirMtime);

        // 对照组：注入空变更集 → 复用旧尺寸（不读真实 journal，结果不随权限漂移）
        var staleAttempt = store.RescanCore(_root, options, default, null,
            forcedDirsOverride: new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.True(staleAttempt.Result is not null,
            $"没有增量基底：{staleAttempt.FallbackReason}；root={_root}；temp={Path.GetTempPath()}");
        var stale = staleAttempt.Result!;
        var staleNode = stale.Result.Root.Children.Single(c => c.Path.Equals(dir, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(100, staleNode.DirectLogicalSize);

        // USN 命中该目录 → 强制重扫，拿到 300
        var fixedUp = store.RescanCore(_root, options, default, null,
            forcedDirsOverride: new HashSet<string>([dir], StringComparer.OrdinalIgnoreCase)).Result;
        Assert.NotNull(fixedUp);
        var node = fixedUp.Result.Root.Children.Single(c => c.Path.Equals(dir, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(300, node.DirectLogicalSize);
        Assert.Equal("exact", fixedUp.Diagnostics?.UsnMode);
        Assert.True(fixedUp.Diagnostics!.UsnForcedDirs >= 1, "USN 命中应记一次强制重扫");
    }

    [Fact]
    public void Schema_V3_Has_Usn_Columns()
    {
        SnapshotSchema.EnsureCreated(DbPath);
        using var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info('snapshots')";
        using var r = cmd.ExecuteReader();
        var columns = new List<string>();
        while (r.Read()) columns.Add(r.GetString(0));
        Assert.Contains("usn_journal_id", columns);
        Assert.Contains("usn_next_usn", columns);
    }

    /// <summary>构造一条最小 USN_RECORD_V2（头 60 + UTF-16 文件名）。</summary>
    private static byte[] BuildV2Record(ulong frn, ulong parent, uint reason, string name)
    {
        int nameBytes = Encoding.Unicode.GetByteCount(name);
        var buf = new byte[60 + nameBytes];
        BitConverter.GetBytes((uint)buf.Length).CopyTo(buf, 0);
        BitConverter.GetBytes((ushort)2).CopyTo(buf, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buf, 6);
        BitConverter.GetBytes(frn).CopyTo(buf, 8);
        BitConverter.GetBytes(parent).CopyTo(buf, 16);
        BitConverter.GetBytes(12345L).CopyTo(buf, 24);   // Usn
        BitConverter.GetBytes(0L).CopyTo(buf, 32);       // TimeStamp
        BitConverter.GetBytes(reason).CopyTo(buf, 40);
        BitConverter.GetBytes(0u).CopyTo(buf, 44);       // SourceInfo
        BitConverter.GetBytes(0u).CopyTo(buf, 48);       // SecurityId
        BitConverter.GetBytes((uint)FileAttributes.Normal).CopyTo(buf, 52);
        BitConverter.GetBytes((ushort)nameBytes).CopyTo(buf, 56);
        BitConverter.GetBytes((ushort)60).CopyTo(buf, 58);
        Encoding.Unicode.GetBytes(name).CopyTo(buf, 60);
        return buf;
    }
}
