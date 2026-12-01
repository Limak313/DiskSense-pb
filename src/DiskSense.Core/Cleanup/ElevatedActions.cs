using System.Diagnostics;
using System.Text.Json;
using DiskSense.Core.Rules;
using DiskSense.Core.Safety;

namespace DiskSense.Core.Cleanup;

/// <summary>提权端只按编译进程序集的规则执行，外部 YAML 用于低权限建议和普通清理。</summary>
internal static class ElevatedActions
{
    private static readonly string[] Allowed = [
        "windows-temp", "wer-reports", "crash-dumps-system", "delivery-optimization",
        "windows-update-cache", "windows-old", "hibernate-file", "winsxs-cleanup",
    ];

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Definitions = new(LoadDefinitions);

    internal static void ValidateRequest(CleanupRule requested, bool forcePermanent)
    {
        if (forcePermanent || !Definitions.Value.TryGetValue(requested.Id, out var definition) ||
            !string.Equals(definition, JsonSerializer.Serialize(requested), StringComparison.Ordinal))
            throw new InvalidOperationException("提权只允许随当前版本提供的内置规则，且须使用规则原有的清理方式。");
    }

    internal static CleanupRule Resolve(string id)
    {
        if (!Definitions.Value.TryGetValue(id, out var definition))
            throw new InvalidDataException("未知或未启用的提权动作。");

        var rule = JsonSerializer.Deserialize<CleanupRule>(definition)!;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemDrive = Path.GetPathRoot(windows);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var target in rule.Targets)
        {
            var separator = target.Path.IndexOf('\\');
            var basePath = (separator < 0 ? target.Path : target.Path[..separator]) switch
            {
                "%SystemRoot%" => windows,
                "%SystemDrive%" => systemDrive,
                "%ProgramData%" => programData,
                _ => null,
            };
            if (separator < 0 || basePath is null || !Path.IsPathFullyQualified(basePath))
                throw new InvalidDataException("内置提权路径无法解析。");
            target.Path = Path.Combine(basePath, target.Path[(separator + 1)..]);
            var full = Guard.ValidateTarget(rule, target.Path, target.Mode);
            Guard.ValidateNoReparseAncestors(rule, full);
        }
        return rule;
    }

    internal static ProcessStartInfo CommandFor(string id)
    {
        var (executable, arguments) = id switch
        {
            "hibernate-file" => ("powercfg.exe", new[] { "/h", "off" }),
            "winsxs-cleanup" => ("Dism.exe", new[] { "/Online", "/Cleanup-Image", "/StartComponentCleanup" }),
            _ => throw new InvalidDataException("未知或未启用的系统命令。"),
        };
        var system = Environment.SystemDirectory;
        if (!Path.IsPathFullyQualified(system))
            throw new InvalidDataException("无法确定 Windows 系统目录。");
        var start = new ProcessStartInfo(Path.Combine(system, executable)) { WorkingDirectory = system };
        // 系统命令从可信的 Windows 目录启动，避免继承可重定向程序的搜索路径。
        var windows = Path.GetDirectoryName(system)!;
        start.Environment["PATH"] = system;
        start.Environment["SystemRoot"] = windows;
        start.Environment["windir"] = windows;
        start.Environment["SystemDrive"] = Path.GetPathRoot(system)!.TrimEnd('\\');
        start.Environment["ComSpec"] = Path.Combine(system, "cmd.exe");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    internal static bool IsAllowed(string id) => Allowed.Contains(id, StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, string> LoadDefinitions()
    {
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "safe", "cautious" })
        {
            var resource = $"DiskSense.BuiltIn.{name}.yaml";
            using var reader = new StreamReader(typeof(ElevatedActions).Assembly.GetManifestResourceStream(resource)!);
            foreach (var rule in RuleEngine.ReadRules(reader, resource).Where(rule => IsAllowed(rule.Id)))
            {
                if (!rule.Enabled || !rule.RequiresAdmin || rule.PerFile || rule.Risk == RiskLevel.Advanced ||
                    rule.Kind is not (RuleAction.Recycle or RuleAction.Permanent or RuleAction.Command))
                    throw new InvalidDataException($"内置提权规则配置无效：{rule.Id}");
                definitions.Add(rule.Id, JsonSerializer.Serialize(rule));
            }
        }
        if (definitions.Count != Allowed.Length)
            throw new InvalidDataException("缺少内置提权规则。");
        return definitions;
    }
}
