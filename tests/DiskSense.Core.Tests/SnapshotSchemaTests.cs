using DiskSense.Core.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>T1：建库幂等、版本写入、版本不符拒绝、损坏库自愈（设计文档 §9）。</summary>
public class SnapshotSchemaTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "disksense-tests-" + Guid.NewGuid().ToString("N"));

    private string DbPath => Path.Combine(_dir, "snapshots.db");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void EnsureCreated_IsIdempotent_AndWritesVersion()
    {
        SnapshotSchema.EnsureCreated(DbPath);
        SnapshotSchema.EnsureCreated(DbPath); // 第二次不炸、不重建

        Assert.Equal(SnapshotSchema.SchemaVersion, ReadVersionFromDb());
    }

    [Fact]
    public void EnsureCreated_CreatesAllTables()
    {
        SnapshotSchema.EnsureCreated(DbPath);

        using var conn = OpenRaw();
        foreach (var table in new[] { "schema_meta", "volumes", "snapshots", "dirs", "top_files", "ext_stats", "file_records" })
        {
            Assert.Equal(1L, CountTable(conn, table));
        }
    }

    [Fact]
    public void EnsureCreated_VersionMismatch_ThrowsWithFoundVersion()
    {
        SnapshotSchema.EnsureCreated(DbPath);
        ExecRaw("UPDATE schema_meta SET value='999' WHERE key='schema_version'");

        var ex = Assert.Throws<SnapshotSchemaException>(() => SnapshotSchema.EnsureCreated(DbPath));
        Assert.Equal(999, ex.FoundVersion);

        // 版本不符不触发重建：库内容保持原样
        Assert.Equal(999, ReadVersionFromDb());
    }

    [Fact]
    public void EnsureCreated_CorruptDb_ArchivesAndRebuilds()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(DbPath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }); // 非 SQLite 文件

        SnapshotSchema.EnsureCreated(DbPath);

        Assert.Equal(SnapshotSchema.SchemaVersion, ReadVersionFromDb());
        Assert.NotEmpty(Directory.GetFiles(_dir, "snapshots.db.corrupt-*"));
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

    private int ReadVersionFromDb()
    {
        using var conn = OpenRaw();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM schema_meta WHERE key='schema_version'";
        return int.Parse((string)cmd.ExecuteScalar()!);
    }

    private void ExecRaw(string sql)
    {
        using var conn = OpenRaw();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long CountTable(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$t";
        cmd.Parameters.AddWithValue("$t", table);
        return (long)cmd.ExecuteScalar()!;
    }
}
