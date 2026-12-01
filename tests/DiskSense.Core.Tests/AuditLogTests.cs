using System.Text.Json;
using DiskSense.Core.Cleanup;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// 审计日志是"删了什么"的唯一凭证：失败条目必须逐条落盘，且带失败归类，
/// 否则事后只能看到"失败 3 项"却不知道为什么失败。
/// </summary>
public class AuditLogTests : IDisposable
{
    private readonly string _dir;

    public AuditLogTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ds-audit-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { }
    }

    [Fact]
    public void Failed_Items_Are_Logged_With_FailureKind_And_Error()
    {
        var report = new CleanupReport
        {
            RuleId = "audit-test",
            RuleTitle = "审计测试",
            Mode = "recycle",
            EndedUtc = DateTime.UtcNow,
        };
        report.Items.Add(new CleanupItemResult { Path = @"C:\Temp\ok.tmp", Bytes = 10, Ok = true });
        report.Items.Add(new CleanupItemResult
        {
            Path = @"C:\Temp\busy.log", Bytes = 5, Ok = false,
            Error = "文件正被其他程序占用（代码 0x00000020）",
            FailureKind = CleanupFailureKind.InUse,
        });
        report.OkCount = 1;
        report.FailCount = 1;

        var result = AuditLog.AppendTo(report, _dir);
        Assert.True(result.Ok, result.Error);
        Assert.True(File.Exists(result.Path));

        var lines = File.ReadAllLines(result.Path);
        Assert.Equal(3, lines.Length); // session + 2 条 item

        using var session = JsonDocument.Parse(lines[0]);
        Assert.Equal("session", session.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, session.RootElement.GetProperty("ok").GetInt32());
        Assert.Equal(1, session.RootElement.GetProperty("failed").GetInt32());

        using var failed = JsonDocument.Parse(lines[2]);
        Assert.Equal("item", failed.RootElement.GetProperty("type").GetString());
        Assert.False(failed.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("InUse", failed.RootElement.GetProperty("failureKind").GetString());
        Assert.Contains("0x00000020", failed.RootElement.GetProperty("error").GetString());

        using var ok = JsonDocument.Parse(lines[1]);
        Assert.True(ok.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("None", ok.RootElement.GetProperty("failureKind").GetString());
        Assert.Equal(JsonValueKind.Null, ok.RootElement.GetProperty("error").ValueKind);
    }

    [Fact]
    public void GuardRejected_Kind_Survives_Audit_RoundTrip()
    {
        var report = new CleanupReport
        {
            RuleId = "audit-guard",
            RuleTitle = "审计-安全拦截",
            Mode = "permanent",
            EndedUtc = DateTime.UtcNow,
        };
        report.Items.Add(new CleanupItemResult
        {
            Path = @"C:\Temp\link", Bytes = 0, Ok = false,
            Error = "对象在清理前变成了链接/挂载点，拒绝删除",
            FailureKind = CleanupFailureKind.GuardRejected,
        });
        report.FailCount = 1;

        var result = AuditLog.AppendTo(report, _dir);
        var item = JsonDocument.Parse(File.ReadAllLines(result.Path)[1]).RootElement;

        Assert.Equal("GuardRejected", item.GetProperty("failureKind").GetString());
        Assert.False(item.GetProperty("ok").GetBoolean());
    }
}
