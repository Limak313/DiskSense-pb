using System.Diagnostics;
using System.Text;
using DiskSense.Core.Cleanup;
using Xunit;

namespace DiskSense.Core.Tests;

public sealed class RecycleBinOperationTests
{
    [Fact]
    public async Task QueryTimeoutDoesNotRequestEmptying()
    {
        var worker = Worker("""
            if ([Console]::ReadLine() -ne 'check') { exit 2 }
            Start-Sleep -Seconds 60
            """);

        var error = await RecycleBinOperation.ExecuteWorkerAsync(worker,
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Contains("超时", error);
        Assert.Contains("未开始清空", error);
    }

    [Fact]
    public async Task CancellationAfterEmptyRequestKillsWorkerAndReportsUnknownResult()
    {
        var worker = Worker("""
            if ([Console]::ReadLine() -ne 'check') { exit 2 }
            [Console]::WriteLine('ready')
            if ([Console]::ReadLine() -ne 'empty') { exit 2 }
            Start-Sleep -Seconds 60
            """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var clock = Stopwatch.StartNew();

        var error = await RecycleBinOperation.ExecuteWorkerAsync(worker,
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), cancellation.Token,
            _ => cancellation.CancelAfter(TimeSpan.FromMilliseconds(500)));

        Assert.Contains("已取消", error);
        Assert.Contains("结果未知", error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task SuccessfulWorkerWaitsForConfirmationAfterQuery()
    {
        var worker = Worker("""
            if ([Console]::ReadLine() -ne 'check') { exit 2 }
            [Console]::WriteLine('ready')
            if ([Console]::ReadLine() -ne 'empty') { exit 2 }
            [Console]::WriteLine('done')
            """);

        var error = await RecycleBinOperation.ExecuteWorkerAsync(worker,
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Null(error);
    }

    private static ProcessStartInfo Worker(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(
            Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        return start;
    }
}
