using Microsoft.Data.Sqlite;

namespace DiskSense.Core.Snapshots;

/// <summary>快照库 schema 版本不符（结构失效，拒绝读写）。FoundVersion 为库中实际版本。</summary>
public sealed class SnapshotSchemaException : Exception
{
    public int? FoundVersion { get; }

    public SnapshotSchemaException(string message, int? foundVersion) : base(message)
        => FoundVersion = foundVersion;
}

/// <summary>
/// 快照库建库、迁移与连接管理。DDL 全部幂等（IF NOT EXISTS），可重复调用；
/// 打开时遇到损坏库（CORRUPT/NOTADB）自动改名 .corrupt-&lt;时间戳&gt; 留档并重建空库——
/// 快照是可牺牲的缓存，正确性由现场扫描兜底；版本低于当前则单事务递进迁移（v1→v2→v3→v4→v5），
/// 迁移失败抛 SnapshotSchemaException fail-closed；版本高于当前直接拒绝。
/// </summary>
public static class SnapshotSchema
{
    public const int SchemaVersion = 5;

    private const int SqliteCorrupt = 11;   // SQLITE_CORRUPT
    private const int SqliteNotADb = 26;    // SQLITE_NOTADB

    private const string Ddl = """
        CREATE TABLE IF NOT EXISTS schema_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);

        CREATE TABLE IF NOT EXISTS volumes(
          volume_id INTEGER PRIMARY KEY,
          root_path TEXT NOT NULL UNIQUE,
          label TEXT);

        CREATE TABLE IF NOT EXISTS snapshots(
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
          file_records_count INTEGER,
          base_snapshot_id INTEGER,
          base_created_utc TEXT,
          chain_depth INTEGER,
          screen_dirs INTEGER,
          rescan_dirs INTEGER,
          fs_name TEXT,
          usn_journal_id INTEGER,
          usn_next_usn INTEGER,
          usn_mode TEXT,
          parent_id INTEGER,
          delta_depth INTEGER NOT NULL DEFAULT 0);

        CREATE TABLE IF NOT EXISTS dirs(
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

        CREATE TABLE IF NOT EXISTS top_files(
          snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
          dir_id INTEGER NOT NULL,
          name TEXT NOT NULL,
          logical_size INTEGER NOT NULL,
          allocated_size INTEGER NOT NULL,
          modified_utc INTEGER NOT NULL,
          attributes INTEGER NOT NULL,
          is_cloud_placeholder INTEGER NOT NULL,
          PRIMARY KEY(snapshot_id, dir_id, name));

        CREATE TABLE IF NOT EXISTS ext_stats(
          snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
          ext TEXT NOT NULL,
          files INTEGER NOT NULL,
          logical_size INTEGER NOT NULL,
          PRIMARY KEY(snapshot_id, ext));

        CREATE TABLE IF NOT EXISTS file_records(
          snapshot_id INTEGER NOT NULL REFERENCES snapshots(snapshot_id) ON DELETE CASCADE,
          dir_id INTEGER NOT NULL,
          name TEXT NOT NULL,
          size INTEGER NOT NULL,
          allocated INTEGER NOT NULL,
          mtime INTEGER NOT NULL,
          attributes INTEGER NOT NULL,
          is_cloud INTEGER NOT NULL,
          ext TEXT,
          change TEXT NOT NULL DEFAULT 'keep',
          PRIMARY KEY(snapshot_id, dir_id, name)) WITHOUT ROWID;
        """;

    /// <summary>确保库存在且 schema 版本匹配；幂等。损坏库自愈（改名留档后重建）。</summary>
    public static void EnsureCreated(string dbPath)
    {
        try
        {
            Init(dbPath);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADb)
        {
            ArchiveCorrupt(dbPath);
            Init(dbPath);
        }
    }

    /// <summary>打开一个已配置 PRAGMA 的连接（busy_timeout / foreign_keys）。调用方负责 Dispose。</summary>
    internal static SqliteConnection OpenConnection(string dbPath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // 避免句柄滞留导致测试与删除库文件失败
        };
        var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        Exec(conn, "PRAGMA busy_timeout=5000;");
        Exec(conn, "PRAGMA foreign_keys=ON;");
        return conn;
    }

    internal static int? ReadVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM schema_meta WHERE key='schema_version'";
        var o = cmd.ExecuteScalar();
        return o is string s && int.TryParse(s, out var v) ? v : null;
    }

    private static void Init(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        using var conn = OpenConnection(dbPath);

        // WAL 是库级持久属性，写在连接打开后的首条命令
        using (var wal = conn.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            wal.ExecuteScalar();
        }

        Exec(conn, Ddl);

        var found = ReadVersion(conn);
        if (found is null)
        {
            Exec(conn, $"INSERT OR REPLACE INTO schema_meta(key, value) VALUES ('schema_version', '{SchemaVersion}');");
        }
        else if (found < SchemaVersion)
        {
            try
            {
                Migrate(conn, found.Value);
            }
            catch (SqliteException ex)
            {
                throw new SnapshotSchemaException(
                    $"快照库 schema 迁移失败（v{found} → v{SchemaVersion}）: {ex.Message}", found);
            }
        }
        else if (found > SchemaVersion)
        {
            throw new SnapshotSchemaException(
                $"快照库 schema 版本过新：库为 {found}，程序需要 {SchemaVersion}", found);
        }
        Exec(conn, "CREATE INDEX IF NOT EXISTS idx_dirs_snapshot_root ON dirs(snapshot_id, path) WHERE parent_dir_id IS NULL;");
    }

    /// <summary>按版本递进迁移（单事务，幂等）。失败由调用方转 SnapshotSchemaException。</summary>
    private static void Migrate(SqliteConnection conn, int fromVersion)
    {
        using var tx = conn.BeginTransaction();
        if (fromVersion < 2) MigrateV1ToV2(conn, tx);
        if (fromVersion < 3) MigrateV2ToV3(conn, tx);
        if (fromVersion < 4) MigrateV3ToV4(conn, tx);
        if (fromVersion < 5 && !ColumnExists(conn, tx, "snapshots", "usn_mode"))
            ExecInTx(conn, tx, "ALTER TABLE snapshots ADD COLUMN usn_mode TEXT;");
        ExecInTx(conn, tx, $"INSERT OR REPLACE INTO schema_meta(key, value) VALUES ('schema_version', '{SchemaVersion}');");
        tx.Commit();
    }

    private static void MigrateV1ToV2(SqliteConnection conn, SqliteTransaction tx)
    {
        // 仅加列，无数据回填；旧快照行新列为 NULL（Load 兼容，作增量基底时由资格闸拒绝）
        foreach (var (column, type) in new[]
                 {
                     ("base_snapshot_id", "INTEGER"), ("base_created_utc", "TEXT"),
                     ("chain_depth", "INTEGER"), ("screen_dirs", "INTEGER"),
                     ("rescan_dirs", "INTEGER"), ("fs_name", "TEXT"),
                 })
        {
            if (!ColumnExists(conn, tx, "snapshots", column))
                ExecInTx(conn, tx, $"ALTER TABLE snapshots ADD COLUMN {column} {type};");
        }
        if (!ColumnExists(conn, tx, "file_records", "ext"))
            ExecInTx(conn, tx, "ALTER TABLE file_records ADD COLUMN ext TEXT;");
    }

    private static void MigrateV2ToV3(SqliteConnection conn, SqliteTransaction tx)
    {
        // USN 检查点（B1/MFT-USN v3）：只加列，旧行 NULL；语义版本也已随之升到 scan.3，
        // 旧快照本来就不会被当作增量基底（资格闸拒绝），列空只是双保险。
        foreach (var column in new[] { "usn_journal_id", "usn_next_usn" })
        {
            if (!ColumnExists(conn, tx, "snapshots", column))
                ExecInTx(conn, tx, $"ALTER TABLE snapshots ADD COLUMN {column} INTEGER;");
        }
    }

    private static void MigrateV3ToV4(SqliteConnection conn, SqliteTransaction tx)
    {
        // B2 快照差异链：只加列，旧快照 parent_id 为 NULL、delta_depth=0，视为链首；
        // 旧 file_records 行 change 默认 keep（全量行），仍可作为差异链的根。
        foreach (var (column, ddl) in new[]
                 {
                     ("parent_id", "INTEGER"),
                     ("delta_depth", "INTEGER NOT NULL DEFAULT 0"),
                 })
        {
            if (!ColumnExists(conn, tx, "snapshots", column))
                ExecInTx(conn, tx, $"ALTER TABLE snapshots ADD COLUMN {column} {ddl};");
        }
        if (!ColumnExists(conn, tx, "file_records", "change"))
            ExecInTx(conn, tx, "ALTER TABLE file_records ADD COLUMN change TEXT NOT NULL DEFAULT 'keep';");
    }

    private static bool ColumnExists(SqliteConnection conn, SqliteTransaction tx, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name = $c";
        cmd.Parameters.AddWithValue("$c", column);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    private static void ExecInTx(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void ArchiveCorrupt(string dbPath)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var src = dbPath + suffix;
            if (!File.Exists(src)) continue;
            var dst = $"{dbPath}.corrupt-{stamp}{suffix}";
            try
            {
                File.Move(src, dst);
            }
            catch (IOException)
            {
                // 目标名冲突或被锁：缓存可牺牲，直接删除让重建继续
                try { File.Delete(src); } catch (IOException) { }
            }
        }
    }
}
