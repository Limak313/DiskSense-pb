namespace DiskSense.Core.Utils;

public static class SizeFormat
{
    /// <summary>人类可读大小（1024 进制），如 "1.2 GB"、"512 B"。</summary>
    public static string Human(long bytes)
    {
        if (bytes == long.MinValue)
            return "-8 EB"; // 防止 -bytes 溢出导致无限递归（理论上不可达，护栏）
        if (bytes < 0)
            return "-" + Human(-bytes);
        if (bytes < 1024)
            return $"{bytes} B";

        double v = bytes;
        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        int u = -1;
        while (v >= 1024 && u < units.Length - 1)
        {
            v /= 1024;
            u++;
        }
        return v >= 100 ? $"{v:F0} {units[u]}" : $"{v:F1} {units[u]}";
    }

    public static string Signed(long bytes) => bytes > 0 ? "+" + Human(bytes) : Human(bytes);

    public static string Percent(long part, long total)
        => total <= 0 ? "0%" : $"{100.0 * part / total:F1}%";

    /// <summary>千分位整数。</summary>
    public static string Count(long n) => n.ToString("N0");
}
