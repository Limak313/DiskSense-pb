namespace DiskSense.Core.Snapshots;

/// <summary>
/// 扫描/聚合语义版本，独立于程序集版本。
///
/// 为什么不用程序集版本：快照可比性只取决于"同一份磁盘会不会被产出成同样的树和同样的数值"。
/// 程序集版本随任何改动变化（UI/CLI/文档），拿它当语义版本会让无关改动把历史快照全判失效；
/// 而本仓库没有设 &lt;Version&gt;，程序集版本恒为 1.0.0，语义真变了也照样放行——
/// 这正是 2026-11-14 体检发现的问题（增量资格闸第 3 道门形同虚设）。
///
/// 递增规则：只要改动会让同一磁盘的扫描结果发生变化（节点集合、数值、时间戳口径、
/// 是否穿透 reparse、云占位符判定、聚合方式），就必须把 <see cref="Version"/> 加一。
/// 递增后果：旧快照在 Load 记 stale，增量资格闸直接拒绝，用户自动回退全量。
/// </summary>
public static class ScanSemantics
{
    /// <summary>
    /// 语义版本号。2026-11-14 由 1 提到 2：增量云占位符聚合改为直接层标记、
    /// 不可访问目录改为恒重扫——两者都改变了树的产出，旧快照不再可逐节点对账。
    /// 2026-11-24 由 2 提到 3（B1）：增量改为 USN journal 变更集与 mtime 初筛取并集，
    /// 纯文件内容修改（不推父目录 mtime）从此也会被重扫，口径与 v2 不同。
    /// </summary>
    public const int Version = 4;

    /// <summary>落库与比对用的字符串形态（snapshots.scanner_version 列）。</summary>
    public static string Current => "scan." + Version;
}
