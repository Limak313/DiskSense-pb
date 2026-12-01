using System.IO;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Cleanup;

/// <summary>从 Windows 读取本机卷实际可用空间，独立于文件处理量。</summary>
public static class VolumeFreeSpace
{
    public static IReadOnlyDictionary<string, long> Capture()
    {
        var samples = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if ((drive.DriveType is DriveType.Fixed or DriveType.Removable) && drive.IsReady)
                    samples.Add(drive.Name, drive.TotalFreeSpace);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 例如可移动卷在两次采样之间被拔出。
            }
        }
        return samples;
    }

    public static string DescribeChange(IReadOnlyDictionary<string, long> before, IReadOnlyDictionary<string, long> after)
    {
        var changes = before.Keys.Where(after.ContainsKey).OrderBy(root => root, StringComparer.OrdinalIgnoreCase)
            .Select(root => $"{root} {SizeFormat.Signed(after[root] - before[root])}").ToArray();
        return changes.Length == 0 ? "卷可用空间变化不可用"
            : $"卷可用空间变化（含同期系统活动） {string.Join("，", changes)}";
    }
}
