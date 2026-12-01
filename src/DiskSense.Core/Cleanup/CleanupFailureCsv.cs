using System.Text;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Cleanup;

/// <summary>
/// 清理失败明细 CSV：路径、大小、原因、failureKind、发生时间。
/// UTF-8 带 BOM，Excel 直接双击打开不乱码；字段按 RFC 4180 转义。
/// </summary>
public static class CleanupFailureCsv
{
    public const string Header = "路径,大小(字节),大小,原因,失败类型,时间(本地)";

    public static string Build(IEnumerable<CleanupItemResult> failures)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Header);
        foreach (var f in failures)
        {
            var reason = CleanupFailure.Describe(f.FailureKind);
            if (!string.IsNullOrWhiteSpace(f.Error) &&
                !f.Error.Contains(reason, StringComparison.Ordinal))
                reason += "：" + f.Error;
            sb.AppendLine(string.Join(",",
                Field(f.Path),
                Field(f.Bytes.ToString()),
                Field(f.Bytes > 0 ? SizeFormat.Human(f.Bytes) : ""),
                Field(reason),
                Field(f.FailureKind.ToString()),
                Field(f.OccurredUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))));
        }
        return sb.ToString();
    }

    /// <summary>写 UTF-8 BOM 文件，返回写入路径。</summary>
    public static string Write(string path, IEnumerable<CleanupItemResult> failures)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(path, Build(failures), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    private static string Field(string? value)
    {
        value ??= "";
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
