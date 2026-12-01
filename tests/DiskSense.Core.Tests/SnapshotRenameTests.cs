using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// B1 后续阶段：USN 目录改名配对（RENAME_OLD_NAME + RENAME_NEW_NAME）→ 整棵子树按新路径复用，
/// 不再把改名后的子目录当成"新目录"整树重扫。文件改名仍交给父目录重枚举（收益为零）。
/// </summary>
public class SnapshotRenameTests : IDisposable
{
    private readonly string _root;
    private readonly string _dbDir;

    public SnapshotRenameTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "disksense-rename-" + Guid.NewGuid().ToString("N"));
        _dbDir = Path.Combine(Path.GetTempPath(), "disksense-rename-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_dbDir);
    }

    public void Dispose()
    {
        TestTrees.TryDeleteTree(_root);
        TestTrees.TryDeleteTree(_dbDir);
    }

    private string DbPath => Path.Combine(_dbDir, "snapshots.db");

    private ScanOptions NewOptions(out List<FileRecord> records)
    {
        records = [];
        return new ScanOptions { LargeFileThresholdBytes = 10, FileSink = new FileRecordBuffer(records) };
    }

    private static UsnRecord Rec(ulong frn, ulong parent, uint reason, string name,
        uint attrs = UsnReason.FileAttributeDirectory)
        => new(12345, frn, parent, reason, attrs, name);

    /// <summary>根下的单层目录改名对（旧/新父目录都是根）。</summary>
    private static IDirectoryRenameMap RenameUnderRoot(string root, string oldName, string newName)
    {
        var records = new List<UsnRecord>
        {
            Rec(200, 100, UsnReason.RenameOldName, oldName),
            Rec(200, 100, UsnReason.RenameNewName, newName),
        };
        return UsnDirectoryRenames.Build(records, new Dictionary<ulong, string> { [100] = root }, root);
    }

    // ---------- 映射本身 ----------

    [Fact]
    public void RenameReasonBits_MatchWin32DocumentedValues()
    {
        // 真实 USN_RECORD_V2 的目录改名位是 0x1000/0x2000（USN_REASON_RENAME_OLD_NAME/NEW_NAME），
        // 不是 0x1/0x2（那是 DATA_OVERWRITE/DATA_EXTEND）。合成测试若只用符号常量会漏掉这个错。
        Assert.Equal(0x00001000u, UsnReason.RenameOldName);
        Assert.Equal(0x00002000u, UsnReason.RenameNewName);
    }

    [Fact]
    public void Build_Pairs_Old_And_New_And_Composes_Nested_Renames()
    {
        // 基底 A\B；先把 B→C（父 A 当时仍是 A），随后 A→D。
        // 读 journal 时父路径已变成 D，所以 B 的旧父解析成 D、旧路径记为 D\B；
        // 映射要靠 A→D + D\B→D\C 两跳把基底 A\B 收到 D\C。
        var records = new List<UsnRecord>
        {
            Rec(300, 100, UsnReason.RenameOldName, "A"),
            Rec(301, 300, UsnReason.RenameOldName, "B"),
            Rec(301, 300, UsnReason.RenameNewName, "C"),
            Rec(300, 100, UsnReason.RenameNewName, "D"),
        };
        var resolved = new Dictionary<ulong, string>
        {
            [100] = _root,
            [300] = Path.Combine(_root, "D"),
        };
        var map = UsnDirectoryRenames.Build(records, resolved, _root);

        Assert.Equal(2, map.Count);
        Assert.Equal(Path.Combine(_root, "D"), map.Remap(Path.Combine(_root, "A")));
        Assert.Equal(Path.Combine(_root, "D", "C", "sub"),
            map.Remap(Path.Combine(_root, "A", "B", "sub")));
    }

    [Fact]
    public void Build_Ignores_File_Rename_And_Out_Of_Root_Moves()
    {
        var fileRename = new List<UsnRecord>
        {
            Rec(500, 100, UsnReason.RenameOldName, "a.bin", (uint)FileAttributes.Normal),
            Rec(500, 100, UsnReason.RenameNewName, "b.bin", (uint)FileAttributes.Normal),
        };
        var map = UsnDirectoryRenames.Build(fileRename,
            new Dictionary<ulong, string> { [100] = _root }, _root);
        Assert.Equal(0, map.Count);

        var moveOut = new List<UsnRecord>
        {
            Rec(600, 100, UsnReason.RenameOldName, "inside"),
            Rec(600, 999, UsnReason.RenameNewName, "outside"),
        };
        var moved = UsnDirectoryRenames.Build(moveOut,
            new Dictionary<ulong, string> { [100] = _root, [999] = @"C:\elsewhere" }, _root);
        Assert.Equal(0, moved.Count);
    }

    [Fact]
    public void Apply_Rewrites_Subtree_And_Clears_Only_Rename_Top_Parent()
    {
        var root = _root;
        var data = Path.Combine(root, "data");
        var old = Path.Combine(data, "old");
        var sub = Path.Combine(old, "sub");
        var baseDirs = new List<DirReuseInfo>
        {
            new(1, null, root, null, false, false),
            new(2, 1, data, null, false, false),
            new(3, 2, old, null, false, false),
            new(4, 3, sub, null, false, false),
        };
        var map = RenameUnderRoot(data, "old", "new");
        var roots = new Dictionary<long, string>();
        var result = IncrementalScan.ApplyDirectoryRenames(baseDirs, map, root, roots);

        Assert.Equal(Path.Combine(data, "new"), result.Single(d => d.DirId == 3).Path);
        Assert.Null(result.Single(d => d.DirId == 3).ParentDirId); // 顶层父链改由新父目录重建
        Assert.Equal(Path.Combine(data, "new", "sub"), result.Single(d => d.DirId == 4).Path);
        Assert.Equal(3, result.Single(d => d.DirId == 4).ParentDirId); // 子树内部父链保留
        Assert.Equal(3, roots.Keys.Single());
    }

    [Fact]
    public void Apply_Rejects_Mapping_When_New_Path_Collides_With_Base()
    {
        var data = Path.Combine(_root, "data");
        var baseDirs = new List<DirReuseInfo>
        {
            new(1, null, _root, null, false, false),
            new(2, 1, data, null, false, false),
            new(3, 2, Path.Combine(data, "old"), null, false, false),
            new(4, 2, Path.Combine(data, "new"), null, false, false),
        };
        var map = RenameUnderRoot(data, "old", "new");
        var roots = new Dictionary<long, string>();
        var result = IncrementalScan.ApplyDirectoryRenames(baseDirs, map, _root, roots);

        Assert.Equal(baseDirs.Select(d => d.Path), result.Select(d => d.Path));
        Assert.Empty(roots);
    }

    // ---------- 端到端：改名后整棵子树复用 ----------

    [Fact]
    public void Renamed_Directory_Subtree_Is_Reused_Without_Rescan_And_Matches_Full()
    {
        var old = Path.Combine(_root, "old");
        Directory.CreateDirectory(Path.Combine(old, "sub", "deep"));
        File.WriteAllBytes(Path.Combine(old, "f.bin"), new byte[40]);
        File.WriteAllBytes(Path.Combine(old, "sub", "s.bin"), new byte[70]);
        File.WriteAllBytes(Path.Combine(old, "sub", "deep", "d.bin"), new byte[90]);

        var options = NewOptions(out var records);
        var store = new SnapshotStore(DbPath);
        store.Save(new Scanner().Scan(_root, options), options, records);

        var map = RenameUnderRoot(_root, "old", "new");
        var renamed = Path.Combine(_root, "new");
        Directory.Move(old, renamed);

        // 根 mtime 必变；new 目录自身 mtime 不变，子树内容未变 → 全部可复用
        var attempt = store.RescanCore(_root, options, default, null,
            new HashSet<string>([_root], StringComparer.OrdinalIgnoreCase), map);
        Assert.NotNull(attempt.Result);
        var inc = attempt.Result!.Result;
        Assert.Equal(1, attempt.Result.Diagnostics!.UsnRenamedDirs);
        // 只枚举根（有些卷上改名会推一下目录自身的 mtime，于是 new 顶层也会被重扫一次）；
        // 关键是 sub/deep 不再入队：整树 4 个目录（root/old/sub/deep）时绝不能回到 4。
        Assert.InRange(inc.ScannedDirCount, 1, 2);

        var newTop = inc.Root.Children.Single(c => c.Path.Equals(renamed, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(inc.Root.Children,
            c => c.Path.Equals(old, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(newTop.Children, c => c.Name == "sub");
        Assert.Equal(200, newTop.LogicalSize);

        // 与改名后的现场全量逐行等价（dirs + file_records）
        var store2 = new SnapshotStore(Path.Combine(_dbDir, "full.db"));
        var fullOptions = NewOptions(out var fullRecords);
        var full = new Scanner().Scan(_root, fullOptions);
        store2.Save(full, fullOptions, fullRecords);

        using var c1 = OpenRaw(DbPath);
        using var c2 = OpenRaw(Path.Combine(_dbDir, "full.db"));
        Assert.Equal(DirRows(c2, 1), DirRows(c1, attempt.Result.Info.SnapshotId));
        Assert.Equal(FileRows(c2, 1), EffectiveFileRows(store, attempt.Result.Info.SnapshotId));
    }

    [Fact]
    public void Cross_Parent_Move_Attaches_Once_Under_New_Parent()
    {
        var a = Path.Combine(_root, "a");
        var b = Path.Combine(_root, "b");
        Directory.CreateDirectory(Path.Combine(a, "movee", "sub"));
        Directory.CreateDirectory(b);
        File.WriteAllBytes(Path.Combine(a, "movee", "m.bin"), new byte[33]);
        File.WriteAllBytes(Path.Combine(a, "movee", "sub", "s.bin"), new byte[44]);

        var options = NewOptions(out var records);
        var store = new SnapshotStore(DbPath);
        store.Save(new Scanner().Scan(_root, options), options, records);

        var oldPath = Path.Combine(a, "movee");
        var newPath = Path.Combine(b, "movee");
        var cross = UsnDirectoryRenames.Build(new List<UsnRecord>
        {
            Rec(200, 100, UsnReason.RenameOldName, "movee"),
            Rec(200, 201, UsnReason.RenameNewName, "movee"),
        }, new Dictionary<ulong, string> { [100] = a, [201] = b }, _root);
        Assert.Equal(1, cross.Count);

        Directory.Move(oldPath, newPath);

        // a/b 的 mtime 都变了；根没变。强制三者，避免测试机 mtime 噪声影响断言
        var forced = new HashSet<string>([_root, a, b], StringComparer.OrdinalIgnoreCase);
        var attempt = store.RescanCore(_root, options, default, null, forced, cross);
        Assert.NotNull(attempt.Result);
        var inc = attempt.Result!.Result;

        var bNode = inc.Root.Children.Single(c => c.Path.Equals(b, StringComparison.OrdinalIgnoreCase));
        var moved = bNode.Children.Single(c => c.Path.Equals(newPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, bNode.Children.Count(c => c.Path.Equals(newPath, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(77, moved.LogicalSize);
        Assert.DoesNotContain(inc.Root.Children.Single(c => c.Path.Equals(a, StringComparison.OrdinalIgnoreCase)).Children,
            c => c.Name == "movee");
    }

    [Fact]
    public void Forced_Change_Inside_Renamed_Subtree_Still_Rescans_That_Dir()
    {
        var old = Path.Combine(_root, "old");
        var newPath = Path.Combine(_root, "new");
        Directory.CreateDirectory(Path.Combine(old, "sub"));
        File.WriteAllBytes(Path.Combine(old, "f.bin"), new byte[40]);
        var file = Path.Combine(old, "sub", "s.bin");
        File.WriteAllBytes(file, new byte[70]);

        var options = NewOptions(out var records);
        var store = new SnapshotStore(DbPath);
        store.Save(new Scanner().Scan(_root, options), options, records);

        var map = RenameUnderRoot(_root, "old", "new");
        Directory.Move(old, newPath);

        // 改名后再改子文件（USN 会把已改名的父目录解析成新路径）：
        // 强制集必须能重写到新路径，否则改名优化会把这次内容变化漏掉。
        var subMtime = Directory.GetLastWriteTimeUtc(Path.Combine(newPath, "sub"));
        File.WriteAllBytes(Path.Combine(newPath, "sub", "s.bin"), new byte[170]);
        Directory.SetLastWriteTimeUtc(Path.Combine(newPath, "sub"), subMtime);

        var forced = new HashSet<string>([_root, Path.Combine(newPath, "sub")], StringComparer.OrdinalIgnoreCase);
        var attempt = store.RescanCore(_root, options, default, null, forced, map);
        Assert.NotNull(attempt.Result);
        var inc = attempt.Result!.Result;

        var newTop = inc.Root.Children.Single(c => c.Path.Equals(newPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(210, newTop.LogicalSize); // 40 + 170
        Assert.True(attempt.Result.Diagnostics!.UsnForcedDirs >= 1);
        Assert.Equal(1, attempt.Result.Diagnostics.UsnRenamedDirs);
        Assert.InRange(inc.ScannedDirCount, 1, 3); // 根 + 可选 new + sub；deep 不存在
    }

    // ---------- SQL 对账辅助（与 SnapshotIncrementalTests 同口径） ----------

    private static SqliteConnection OpenRaw(string path)
    {
        var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        conn.Open();
        return conn;
    }

    private static Dictionary<string, (string Name, long Dl, long Da, long Df, long Dd, long Tl, long Ta, long Tf, long Td, int Rp, int Ia, int Hc)> DirRows(
        SqliteConnection conn, long sid)
    {
        var map = new Dictionary<string, (string, long, long, long, long, long, long, long, long, int, int, int)>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT path, name, direct_logical, direct_allocated, direct_files, direct_dirs,
                   tree_logical, tree_allocated, tree_files, tree_dirs,
                   is_reparse, is_inaccessible, has_cloud
            FROM dirs WHERE snapshot_id = $sid
            """;
        cmd.Parameters.AddWithValue("$sid", sid);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(0)] = (
                r.GetString(1),
                r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9),
                r.GetInt64(10) != 0 ? 1 : 0, r.GetInt64(11) != 0 ? 1 : 0, r.GetInt64(12) != 0 ? 1 : 0);
        }
        return map;
    }

    private static HashSet<(string Path, long Size, long Alloc, int Cloud, string? Ext)> FileRows(
        SqliteConnection conn, long sid)
    {
        var set = new HashSet<(string, long, long, int, string?)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.path, f.name, f.size, f.allocated, f.is_cloud, f.ext
            FROM file_records f JOIN dirs d ON d.snapshot_id = f.snapshot_id AND d.dir_id = f.dir_id
            WHERE f.snapshot_id = $sid
            """;
        cmd.Parameters.AddWithValue("$sid", sid);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var key = r.GetString(0).TrimEnd('\\') + "\\" + r.GetString(1);
            set.Add((key, r.GetInt64(2), r.GetInt64(3), r.GetInt64(4) != 0 ? 1 : 0, r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return set;
    }

    private static HashSet<(string Path, long Size, long Alloc, int Cloud, string? Ext)> EffectiveFileRows(
        SnapshotStore store, long sid)
    {
        var set = new HashSet<(string, long, long, int, string?)>();
        foreach (var r in store.ReadEffectiveFileRecords(sid))
        {
            var key = r.DirPath.TrimEnd('\\') + "\\" + r.Name;
            set.Add((key, r.LogicalSize, r.AllocatedSize, r.IsCloudPlaceholder ? 1 : 0, r.Ext));
        }
        return set;
    }
}
