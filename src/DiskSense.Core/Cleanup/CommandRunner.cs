using System.Diagnostics;
using DiskSense.Core.Rules;

namespace DiskSense.Core.Cleanup;

/// <summary>直接启动已批准的 Windows 系统程序，参数由程序集固定。</summary>
internal static class CommandRunner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(45);

    internal static CleanupReport Execute(CleanupRule rule)
    {
        var start = ElevatedActions.CommandFor(rule.Id);
        start.CreateNoWindow = true;
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;

        var report = new CleanupReport
        {
            RuleId = rule.Id,
            RuleTitle = rule.Title,
            Mode = "command",
        };

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动系统程序。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (process.WaitForExit((int)Timeout.TotalMilliseconds))
        {
            report.CommandOk = process.ExitCode == 0;
        }
        else
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }

        report.CommandOutput = (output.GetAwaiter().GetResult() + "\n" + error.GetAwaiter().GetResult()).Trim();
        report.Items.Add(new CleanupItemResult
        {
            Path = start.FileName,
            Ok = report.CommandOk,
            Error = report.CommandOk ? null : "系统命令失败或超时",
        });
        if (report.CommandOk) report.OkCount++; else report.FailCount++;
        report.EndedUtc = DateTime.UtcNow;
        return report;
    }
}
