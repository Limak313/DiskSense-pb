using System.Text;
using DiskSense.Core.Cleanup;
using Xunit;

namespace DiskSense.Core.Tests;

public class CleanupFailureCsvTests : IDisposable
{
    private readonly string _dir;

    public CleanupFailureCsvTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ds-csv-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { }
    }

    private static CleanupItemResult Failure(string path, long bytes = 2048,
        CleanupFailureKind kind = CleanupFailureKind.InUse, string? error = null) => new()
    {
        Path = path,
        Bytes = bytes,
        Ok = false,
        Error = error ?? CleanupFailure.Describe(kind),
        FailureKind = kind,
        OccurredUtc = new DateTime(2026, 11, 24, 8, 30, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void Write_Has_Bom_And_One_Row_Per_Failure()
    {
        var items = new[]
        {
            Failure(@"C:\tmp\locked1.bin"),
            Failure(@"C:\tmp\locked2.bin", kind: CleanupFailureKind.NoPermission),
        };
        var path = Path.Combine(_dir, "failures.csv");

        CleanupFailureCsv.Write(path, items);

        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length > 3);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        var lines = File.ReadAllText(path, Encoding.UTF8)
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length); // 表头 + 2 条失败
        Assert.Contains("locked1.bin", lines[1]);
        Assert.Contains("InUse", lines[1]);
        Assert.Contains("NoPermission", lines[2]);
        Assert.Contains("2026-11-24", lines[1]);
    }

    [Fact]
    public void Csv_Escapes_Comma_And_Quote()
    {
        var item = Failure(@"C:\tmp\a,b""c.bin", error: "被占用, 请重试");
        var text = CleanupFailureCsv.Build([item]);

        Assert.Contains("\"C:\\tmp\\a,b\"\"c.bin\"", text);
        Assert.Contains("\"文件正被", text);
        Assert.Contains("请重试\"", text);
        Assert.StartsWith(CleanupFailureCsv.Header, text);
    }
}
