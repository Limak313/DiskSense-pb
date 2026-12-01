using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using DiskSense.Core.Native;
using DiskSense.Core.Rules;

namespace DiskSense.Core.Cleanup;

/// <summary>GUI 和 CLI 共用的规则执行入口。</summary>
public static class CleanupService
{
    public static CleanupReport ExecuteRule(CleanupRule rule, bool forcePermanent,
        CancellationToken ct, Action<string>? progress = null,
        IReadOnlySet<string>? onlyPaths = null)
    {
        ct.ThrowIfCancellationRequested();
        if (rule.RequiresAdmin || rule.Kind == RuleAction.Command)
        {
            if (onlyPaths is not null)
                throw new InvalidOperationException("管理员规则和系统命令按内置范围执行。");
            ElevatedActions.ValidateRequest(rule, forcePermanent);
            if (!NativeMethods.IsElevated())
                return RunElevated(rule.Id, ct);

            // 前端本身已由用户提权时也使用同一份内置策略。
            var report = ExecuteApprovedAction(rule.Id);
            AuditLog.Attach(report, elevated: true);
            return report;
        }

        return CleanupExecutor.Execute(rule, forcePermanent, ct, progress, onlyPaths);
    }

    internal static CleanupReport ExecuteApprovedAction(string action)
    {
        var rule = ElevatedActions.Resolve(action);
        return rule.Kind == RuleAction.Command ? CommandRunner.Execute(rule) : CleanupExecutor.ExecuteElevated(rule);
    }

    private static CleanupReport RunElevated(string action, CancellationToken ct)
    {
        var helper = Environment.ProcessPath is { } path ? ElevatedJob.HelperFor(path) : null;
        if (helper is null)
            throw new InvalidOperationException("未找到与当前 DiskSense 配套的提权助手。");

        var job = new ElevatedJob(action, Guid.NewGuid(), Environment.ProcessId);
        using var pipe = new NamedPipeServerStream(job.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(helper)!,
        };
        foreach (var argument in job.Arguments)
            start.ArgumentList.Add(argument);

        using var process = StartElevated(start);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connection.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            ElevatedJob.AuthorizeAsync(pipe, process.Id, connection.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("等待本次提权助手连接超时。");
        }

        // 授权完成后的操作可能已开始。等待结果并审计，即使调用方随后取消批处理。
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(46));
        ElevatedReply reply;
        try
        {
            reply = ElevatedJob.ReadReplyAsync(pipe, deadline.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("等待提权助手返回结果超时，执行结果未知。");
        }
        if (reply.Error is not null || reply.Report is not { } report || report.RuleId != action)
            throw new InvalidOperationException(reply.Error ?? "提权助手未返回匹配的清理结果。");

        AuditLog.Attach(report, elevated: true);
        return report;
    }

    private static Process StartElevated(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException("提权助手启动失败。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("用户拒绝了 UAC 提权请求", ex);
        }
    }
}
