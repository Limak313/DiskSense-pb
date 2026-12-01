using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>S1 验收：v1 库自动迁移到 v2，数据保留、列就位、幂等、旧快照仍可载入。</summary>
public class SnapshotSchemaMigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "disksense-tests-" + Guid.NewGuid().ToString("N"));

    /// <summary>模拟 v1 库：不含 v2 新列，schema_version=1，含一份旧快照（含根目录行）。</summary>
    private const string V1Ddl = """
        CREATE TABLE schema_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE volumes(
          volume_id INTEGER PRIMARY KEY,
          root_path TEXT NOT NULL UNIQUE,
          label TEXT);
        CREATE TABLE snapshots(
          snapshot_id INTEGER PRIMARY KEY,
          volume_id INTEGER NOT NULL REFERENCES volumes(volume_id),
          created_utc TEXT NOT NULL,
          kind TEXT NOT NULL DEFAULT 'full',
          root_path TEXT NOT NULL,
          cluster_size INTEGER NOT NULL,
          workers INTEGER NOT NULL,
          elapsed_ms INTEGER NOT NULL,
          total_logical INTEGER NOT NULL,
          total_allocated INTEGER NOT NULL,
          file_count INTEGER NOT NULL,
          dir_count INTEGER NOT NULL,
          scanned_dir_count INTEGER,
          inaccessible_count INTEGER,
          reparse_count INTEGER,
          cloud_file_count INTEGER,
          was_cancelled INTEGER NOT NULL DEFAULT 0,
          scanner_version TEXT NOT NULL,
          large_file_threshold INTEGER NOT NULL,
          top_file_count INTEGER NOT NULL,
          serial_number TEXT,
          total_bytes INTEGER,
          free_bytes INTEGER,
          has_ext_stats INTEGER NOT NULL DEFAULT 1,
          ledger_enabled INTEGER NOT NULL DEFAULT 0,
          file_records_count INTEGER);
        CREATE TABLE dirs(
          snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
          dir_id INTEGER NOT NULL,
          parent_dir_id INTEGER,
          name TEXT NOT NULL,
          path TEXT NOT NULL,
          direct_logical INTEGER NOT NULL,
          direct_allocated INTEGER NOT NULL,
          direct_files INTEGER NOT NULL,
          direct_dirs INTEGER NOT NULL,
          tree_logical INTEGER NOT NULL,
          tree_allocated INTEGER NOT NULL,
          tree_files INTEGER NOT NULL,
          tree_dirs INTEGER NOT NULL,
          is_reparse INTEGER NOT NULL,
          is_inaccessible INTEGER NOT NULL,
          has_cloud INTEGER NOT NULL,
          modified_utc INTEGER,
          PRIMARY KEY(snapshot_id, dir_id));
        CREATE TABLE top_files(
          snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
          dir_id INTEGER NOT NULL,
          name TEXT NOT NULL,
          logical_size INTEGER NOT NULL,
          allocated_size INTEGER NOT NULL,
          modified_utc INTEGER NOT NULL,
          attributes INTEGER NOT NULL,
          is_cloud_placeholder INTEGER NOT NULL,
          PRIMARY KEY(snapshot_id, dir_id, name));
        CREATE TABLE ext_stats(
          snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
          ext TEXT NOT NULL,
          files INTEGER NOT NULL,
          logical_size INTEGER NOT NULL,
          PRIMARY KEY(snapshot_id, ext));
        CREATE TABLE file_records(
          snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
          dir_id INTEGER NOT NULL,
          name TEXT NOT NULL,
          size INTEGER NOT NULL,
          allocated INTEGER NOT NULL,
          mtime INTEGER NOT NULL,
          attributes INTEGER NOT NULL,
          is_cloud INTEGER NOT NULL,
          PRIMARY KEY(snapshot_id, dir_id, name)) WITHOUT ROWID;
        """;

    private string DbPath => Path.Combine(_dir, "snapshots.db");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>搭 v1 库：全部 v1 表 + version=1 + 一份旧全量快照（含根目录行）。</summary>
    private void CreateV1Database(string rootPath)
    {
        Directory.CreateDirectory(_dir);
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        conn.Open();
        Exec(conn, V1Ddl);
        Exec(conn, "INSERT INTO schema_meta VALUES ('schema_version', '1')");
        Exec(conn, "INSERT INTO volumes(volume_id, root_path, label) VALUES (1, 'C:\\', 'Windows-SSD')");
        // 快照时间必须相对"现在"生成：用写死日期的话，一旦超过失效阈值（7 天）用例就永久变红。
        var createdUtc = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");
        Exec(conn, """
            INSERT INTO snapshots(snapshot_id, volume_id, created_utc, kind, root_path,
              cluster_size, workers, elapsed_ms, total_logical, total_allocated, file_count, dir_count,
              scanned_dir_count, inaccessible_count, reparse_count, cloud_file_count, was_cancelled,
              scanner_version, large_file_threshold, top_file_count, serial_number, total_bytes, free_bytes,
              has_ext_stats, ledger_enabled, file_records_count)
            VALUES (1, 1, $created, 'full', $root,
              4096, 8, 1000, 100, 100, 1, 0, 1, 0, 0, 0, 0, '1.0.0', 67108864, 100, NULL, 1000, 500, 1, 1, 0)
            """, ("$root", rootPath), ("$created", createdUtc));
        Exec(conn, """
            INSERT INTO dirs(snapshot_id, dir_id, parent_dir_id, name, path,
              direct_logical, direct_allocated, direct_files, direct_dirs,
              tree_logical, tree_allocated, tree_files, tree_dirs,
              is_reparse, is_inaccessible, has_cloud, modified_utc)
            VALUES (1, 1, NULL, '', $root, 100, 100, 1, 0, 100, 100, 1, 0, 0, 0, 0, NULL)
            """, ("$root", rootPath));
    }

    [Fact]
    public void Migrate_FromV1Db_PreservesData_AddsColumns_AndOldSnapshotLoads()
    {
        var rootPath = Path.Combine(_dir, "vol");
        Directory.CreateDirectory(rootPath);
        CreateV1Database(rootPath);

        var load = new SnapshotStore(DbPath).Load(1, rootPath, // 触发迁移
            context: new SnapshotContext("1.0.0", null, 500, DateTime.UtcNow)); // free 与假行一致，避免漂移 stale

        Assert.Equal(SnapshotSchema.SchemaVersion, ReadVersion());
        AssertColumns("snapshots", "base_snapshot_id", "base_created_utc", "chain_depth", "screen_dirs", "rescan_dirs", "fs_name",
            "parent_id", "delta_depth", "usn_mode");
        AssertColumns("file_records", "ext", "change");

        // 旧快照数据保留且可载入
        Assert.Equal(1L, Scalar("SELECT count(*) FROM snapshots"));
        Assert.Equal(SnapshotValidity.Valid, load.Validity);
        Assert.NotNull(load.Result);
        Assert.Equal(rootPath, load.Result!.RootPath);
        Assert.Equal(100, load.Result.TotalLogical);
    }

    [Fact]
    public void Migrate_IsIdempotent_AndDataIntact()
    {
        var rootPath = Path.Combine(_dir, "vol");
        Directory.CreateDirectory(rootPath);
        CreateV1Database(rootPath);

        SnapshotSchema.EnsureCreated(DbPath);
        SnapshotSchema.EnsureCreated(DbPath);

        Assert.Equal(SnapshotSchema.SchemaVersion, ReadVersion());
        Assert.Equal(1L, Scalar("SELECT count(*) FROM snapshots"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM dirs"));
    }

    [Fact]
    public void FreshDb_ContainsCurrentColumns()
    {
        SnapshotSchema.EnsureCreated(DbPath);

        Assert.Equal(SnapshotSchema.SchemaVersion, ReadVersion());
        AssertColumns("snapshots", "base_snapshot_id", "base_created_utc", "chain_depth", "screen_dirs", "rescan_dirs", "fs_name",
            "parent_id", "delta_depth", "usn_mode");
        AssertColumns("file_records", "ext", "change");
    }

    private int ReadVersion()
    {
        using var conn = OpenRaw();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CAST(value AS INTEGER) FROM schema_meta WHERE key='schema_version'";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void AssertColumns(string table, params string[] columns)
    {
        using var conn = OpenRaw();
        foreach (var c in columns)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name = $c";
            cmd.Parameters.AddWithValue("$c", c);
            Assert.Equal(1L, cmd.ExecuteScalar());
        }
    }

    private static void Exec(SqliteConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenRaw()
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        conn.Open();
        return conn;
    }

    private object Scalar(string sql)
    {
        using var conn = OpenRaw();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()!;
    }
}
