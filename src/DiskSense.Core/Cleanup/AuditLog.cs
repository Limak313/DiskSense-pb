using System.Text.Json;
using DiskSense.Core.Rules;

namespace DiskSense.Core.Cleanup;

/// <summary>
/// JSONL 审计日志：每次清理逐条记录，可回溯"何时/依何规则/删了什么/去了哪"。
/// 位置: %LOCALAPPDATA%\DiskSense\audit\&lt;会话时间戳&gt;.jsonl
/// </summary>
public static class AuditLog
{
    private static readonly object Lock = new();

    public static string AuditDir
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("DISKSENSE_AUDIT_DIR");
            var dir = string.IsNullOrWhiteSpace(overrideDir)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DiskSense", "audit")
                : Path.GetFullPath(overrideDir);
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>审计写入结果：Path 为空表示写入失败，Error 携带原因（必须上浮给用户）。</summary>
    public sealed record AppendResult(string Path, string? Error)
    {
        public bool Ok => Error is null && Path.Length > 0;
    }

    public static AppendResult Append(CleanupReport report) => AppendTo(report, AuditDir);

    internal static void Attach(CleanupReport report, bool elevated = false)
    {
        try
        {
            var result = AppendTo(report, AuditDir, elevated);
            report.LogFile = result.Path;
            report.LogError = result.Error;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            report.LogError = $"审计日志写入失败: {ex.Message}";
        }
    }

    /// <summary>写到指定目录（测试用临时目录；生产一律走 <see cref="Append"/>）。</summary>
    internal static AppendResult AppendTo(CleanupReport report, string dir, bool elevated = false)
    {
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir,
            $"clean_{report.StartedUtc:yyyyMMdd_HHmmss}_{Sanitize(report.RuleId)}.jsonl");
        try
        {
            var lines = new List<string>
            {
                Json(new
                {
                    type = "session",
                    rule = report.RuleId,
                    title = report.RuleTitle,
                    mode = report.Mode,
                    startedUtc = report.StartedUtc,
                    endedUtc = report.EndedUtc,
                    ok = report.OkCount,
                    failed = report.FailCount,
                    bytesDeleted = report.BytesDeleted,
                    user = Environment.UserName,
                    elevated = elevated || Native.NativeMethods.IsElevated(),
                }),
            };
            foreach (var item in report.Items)
            {
                lines.Add(Json(new
                {
                    type = "item",
                    rule = report.RuleId,
                    path = item.Path,
                    bytes = item.Bytes,
                    ok = item.Ok,
                    error = item.Error,
                    failureKind = item.FailureKind.ToString(),
                }));
            }
            lock (Lock)
                File.AppendAllLines(file, lines);
            return new AppendResult(file, null);
        }
        catch (Exception ex)
        {
            // 审计是"删了什么"的唯一凭证，失败必须上浮给调用方提示用户
            return new AppendResult("", $"审计日志写入失败: {ex.Message}");
        }
    }

    private static string Json(object o)
        => JsonSerializer.Serialize(o, JsonOpts.Indented);

    private static string Sanitize(string id)
        => new(id.Where(char.IsLetterOrDigit).ToArray());

    private static class JsonOpts
    {
        public static readonly JsonSerializerOptions Indented = new()
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
    }
}
