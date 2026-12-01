using System.IO;
using DiskSense.Core.Models;

namespace DiskSense.Core.Scanning;

public static class VolumeService
{
    /// <summary>枚举所有就绪卷的容量信息。</summary>
    public static IReadOnlyList<VolumeInfo> GetVolumes()
    {
        var list = new List<VolumeInfo>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!d.IsReady)
                continue;
            try
            {
                string label = "";
                try { label = d.VolumeLabel; } catch { /* 部分卷不允许读取卷标 */ }

                list.Add(new VolumeInfo(
                    d.Name, label, d.DriveType,
                    d.TotalSize, d.AvailableFreeSpace,
                    Native.NativeMethods.GetClusterSize(d.Name)));
            }
            catch
            {
                // 个别卷枚举属性失败（如断开的网络映射），跳过
            }
        }
        return list;
    }
}
