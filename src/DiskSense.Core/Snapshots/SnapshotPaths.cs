namespace DiskSense.Core.Snapshots;

/// <summary>
/// 快照缓存默认位置（与审计同走 %LOCALAPPDATA%\DiskSense 约定，见 docs/设计-SQLite快照缓存-v1.md）。
/// 测试与多库场景请用 SnapshotStore 的显式 dbPath 构造，不要依赖这里的默认值。
/// </summary>
public static class SnapshotPaths
{
    public static string CacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DiskSense", "cache");

    /// <summary>
    /// 默认快照库路径。支持 `DISKSENSE_SNAPSHOT_DB` 覆盖（GUI/CLI 验收脚本用来把写操作导向临时库，
    /// 别在真实库上跑删除类断言）。
    /// </summary>
    public static string DefaultDbPath => Environment.GetEnvironmentVariable("DISKSENSE_SNAPSHOT_DB") is { Length: > 0 } overridden
        ? overridden
        : Path.Combine(CacheDir, "snapshots.db");
}
