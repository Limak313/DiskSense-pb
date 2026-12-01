using System.IO.Enumeration;

namespace DiskSense.Core.Rules;

/// <summary>清理动作类型。</summary>
public enum RuleAction
{
    /// <summary>目标移入回收站（IFileOperation / SHFileOperation）。</summary>
    Recycle,

    /// <summary>直接永久删除（仅限缓存类，且用户可在设置里改为回收站）。</summary>
    Permanent,

    /// <summary>清空整个回收站（SHEmptyRecycleBin）。</summary>
    EmptyRecycleBin,

    /// <summary>包装官方命令（DISM/powercfg/vssadmin/docker），交提权助手执行。</summary>
    Command,
}

/// <summary>风险分级。</summary>
public enum RiskLevel
{
    /// <summary>安全：可移入回收站的规则可加入默认批量清理。</summary>
    Safe,

    /// <summary>谨慎：需逐条勾选。</summary>
    Cautious,

    /// <summary>高危：默认隐藏，需在设置中解锁。</summary>
    Advanced,
}

/// <summary>单个清理目标。</summary>
public sealed class RuleTarget
{
    /// <summary>目标路径；支持环境变量（%LOCALAPPDATA%）与通配符（仅最后一段）。</summary>
    public string Path { get; set; } = "";

    /// <summary>contents=清空目录内容（保留目录）；whole=删除整个目录；file=单个文件。</summary>
    public string Mode { get; set; } = "contents";
}

/// <summary>清理规则（rules/*.yaml 定义）。</summary>
public sealed class CleanupRule
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>safe | cautious | advanced</summary>
    public string Category { get; set; } = "safe";
    /// <summary>delete-recycle | delete-permanent | empty-recycle-bin | command</summary>
    public string Action { get; set; } = "delete-recycle";
    public bool RequiresAdmin { get; set; }
    /// <summary>这些进程在运行时必须跳过（如浏览器缓存规则对应浏览器进程）。</summary>
    public List<string> Browsers { get; set; } = new();
    /// <summary>是什么（面向用户的说明）。</summary>
    public string Description { get; set; } = "";
    /// <summary>为什么可删。</summary>
    public string Why { get; set; } = "";
    /// <summary>如何恢复/后果。</summary>
    public string Recover { get; set; } = "";
    public List<RuleTarget> Targets { get; set; } = new();
    /// <summary>action=command 时要执行的官方命令（只来自随程序分发的规则文件）。</summary>
    public string? Command { get; set; }
    /// <summary>排除的文件名模式（win32 通配符），相对任意 target 生效。</summary>
    public List<string> Exclude { get; set; } = new();
    /// <summary>包含的文件名模式（win32 通配符）；空列表 = 全部匹配。通常配合 mode: files 使用。</summary>
    public List<string> Include { get; set; } = new();
    /// <summary>UI 提示：逐文件勾选（建议页展开文件明细，由用户逐个决定）。</summary>
    public bool PerFile { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>条目名是否命中 Include（空 Include = 全部命中）。</summary>
    public bool MatchesInclude(string name)
        => Include is not { Count: > 0 } ||
           Include.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));

    /// <summary>条目名是否命中 Exclude。</summary>
    public bool MatchesExclude(string name)
        => Exclude.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));

    public RiskLevel Risk => Category.ToLowerInvariant() switch
    {
        "safe" => RiskLevel.Safe,
        "cautious" => RiskLevel.Cautious,
        "advanced" => RiskLevel.Advanced,
        _ => RiskLevel.Cautious,
    };

    public bool CanIncludeInSafeBatch => Risk == RiskLevel.Safe && Kind == RuleAction.Recycle && !PerFile;

    public RuleAction EffectiveAction(bool forcePermanent)
        => forcePermanent && Kind == RuleAction.Recycle ? RuleAction.Permanent : Kind;

    public RuleAction Kind => Action.ToLowerInvariant() switch
    {
        "delete-recycle" => RuleAction.Recycle,
        "delete-permanent" => RuleAction.Permanent,
        "empty-recycle-bin" => RuleAction.EmptyRecycleBin,
        "command" => RuleAction.Command,
        _ => RuleAction.Recycle,
    };
}
