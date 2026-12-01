using System.IO;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Models;

/// <summary>一个逻辑卷（盘符）的容量信息。</summary>
public sealed record VolumeInfo(
    string Name,          // 带尾反斜杠的根，如 "C:\"
    string Label,
    DriveType Type,
    long TotalBytes,
    long FreeBytes,
    uint ClusterSize)
{
    public long UsedBytes => TotalBytes - FreeBytes;

    public bool CanScan => Type is DriveType.Fixed or DriveType.Removable;

    public string SizeTextOfTotal => SizeFormat.Human(TotalBytes);

    public string SizeTextOfUsed => SizeFormat.Human(UsedBytes);

    public string UsagePercent => SizeFormat.Percent(UsedBytes, TotalBytes);
}
