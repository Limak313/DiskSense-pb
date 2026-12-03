using System.Diagnostics;
using DiskSense.Core.Native;

namespace DiskSense.Core.Cleanup;

/// <summary>把可能阻塞的 Windows 回收站调用放在可终止的普通权限进程中。</summary>
internal static class RecycleBinOperation
{
    internal const string WorkerArgument = "--recycle-bin-worker";
    private const string Check = "check";
    private const string Ready = "ready";
    private const string Empty = "empty";
    private const string Done = "done";

    internal static string? Execute(CancellationToken ct, Action<string>? progress)
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "disksense.exe");
        if (!File.Exists(cli))
            return "未找到配套的 DiskSense 命令行程序，未开始清空。";

        using var mutex = new Mutex(false, @"Local\DiskSense.EmptyRecycleBin");
        try
        {
            if (!mutex.WaitOne(0))
                return "另一个 DiskSense 实例正在处理回收站，未开始清空。";
        }
        catch (AbandonedMutexException)
        {
            // 上次调用方退出后，此处已取得锁，仍须重新查询回收站。
        }

        try
        {
            var start = new ProcessStartInfo(cli);
            start.ArgumentList.Add(WorkerArgument);
            return ExecuteWorkerAsync(start, TimeSpan.FromSeconds(12), TimeSpan.FromMinutes(2),
                ct, progress).GetAwaiter().GetResult();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal static async Task<string?> ExecuteWorkerAsync(ProcessStartInfo start,
        TimeSpan queryTimeout, TimeSpan emptyTimeout, CancellationToken ct, Action<string>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start) ?? throw new IOException("无法启动回收站工作进程。");
        var emptyRequested = false;
        try
        {
            using var query = CancellationTokenSource.CreateLinkedTokenSource(ct);
            query.CancelAfter(queryTimeout);
            var input = process.StandardInput;
            var output = process.StandardOutput;
            await input.WriteLineAsync(Check.AsMemory(), query.Token).ConfigureAwait(false);
            await input.FlushAsync(query.Token).ConfigureAwait(false);
            var ready = await output.ReadLineAsync().WaitAsync(query.Token).ConfigureAwait(false);
            if (ready != Ready)
                return ready ?? "回收站工作进程提前退出，未开始清空。";

            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Windows 正在清空回收站…");
            using var empty = CancellationTokenSource.CreateLinkedTokenSource(ct);
            empty.CancelAfter(emptyTimeout);
            emptyRequested = true;
            await input.WriteLineAsync(Empty.AsMemory(), empty.Token).ConfigureAwait(false);
            await input.FlushAsync(empty.Token).ConfigureAwait(false);
            var result = await output.ReadLineAsync().WaitAsync(empty.Token).ConfigureAwait(false);
            return result == Done ? null : result ?? "回收站工作进程提前退出，清空结果未知。";
        }
        catch (OperationCanceledException)
        {
            var reason = ct.IsCancellationRequested ? "已取消" : "Windows 回收站响应超时";
            return emptyRequested
                ? $"{reason}，已停止等待，清空结果未知。已删除的内容无法撤销。"
                : $"{reason}，未开始清空回收站。";
        }
        catch (IOException ex)
        {
            return $"回收站工作进程通信中断，{(emptyRequested ? "清空结果未知" : "未开始清空")}。{ex.Message}";
        }
        finally
        {
            // 关闭输入也会通知工作进程退出，包含父进程被关闭的情况。
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                process.WaitForExit(2_000);
            }
        }
    }

    internal static async Task<int> RunWorkerAsync()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var input = new StreamReader(Console.OpenStandardInput());
        if (await input.ReadLineAsync().ConfigureAwait(false) != Check) return 2;

        var emptyRequest = input.ReadLineAsync();
        var query = Task.Run(ShellOps.QueryRecycleBin);
        if (await Task.WhenAny(emptyRequest, query).ConfigureAwait(false) != query) return 2;
        var (queryResult, items) = await query.ConfigureAwait(false);
        if (queryResult != 0)
        {
            Console.WriteLine($"Windows 查询回收站失败（0x{queryResult:X8}），未开始清空。");
            return 1;
        }

        Console.WriteLine(Ready);
        if (await emptyRequest.ConfigureAwait(false) != Empty) return 2;
        if (items == 0)
        {
            Console.WriteLine(Done);
            return 0;
        }
        var parentDisconnected = input.ReadLineAsync();
        var operation = Task.Run(ShellOps.EmptyRecycleBin);
        if (await Task.WhenAny(parentDisconnected, operation).ConfigureAwait(false) != operation) return 2;
        var hr = await operation.ConfigureAwait(false);
        Console.WriteLine(hr == 0 ? Done : $"Windows 清空回收站失败（0x{hr:X8}），可能已部分清空。");
        return hr == 0 ? 0 : 1;
    }
}
