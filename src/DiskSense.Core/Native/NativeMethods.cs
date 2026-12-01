using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DiskSense.Core.Native;

public static class NativeMethods
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(
        string lpRootPathName,
        out uint lpSectorsPerCluster,
        out uint lpBytesPerSector,
        out uint lpNumberOfFreeClusters,
        out uint lpTotalNumberOfClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        in Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

    /// <summary>取卷簇大小；失败回退 4096。</summary>
    public static uint GetClusterSize(string volumeRoot)
    {
        try
        {
            var root = volumeRoot.EndsWith('\\') ? volumeRoot : volumeRoot + "\\";
            if (GetDiskFreeSpaceW(root, out var sectors, out var bytes, out _, out _) && sectors > 0)
                return sectors * bytes;
        }
        catch
        {
            // 非 NTFS 卷/网络卷等，回退默认簇大小
        }
        return 4096;
    }

    /// <summary>
    /// 取卷序列号、卷标与文件系统名；失败返回 null（失效校验降级为跳过序列号比对，不阻断）。
    /// 序列号用于快照失效判定；fs 名用于增量重扫资格闸（非 NTFS 拒绝）。
    /// </summary>
    public static (uint? SerialNumber, string? Label, string? FsName) GetVolumeInfo(string volumeRoot)
    {
        try
        {
            var root = volumeRoot.EndsWith('\\') ? volumeRoot : volumeRoot + "\\";
            var name = new StringBuilder(261);
            var fs = new StringBuilder(64);
            if (GetVolumeInformationW(root, name, (uint)name.Capacity, out var serial,
                                      out _, out _, fs, (uint)fs.Capacity))
            {
                return (serial,
                        name.Length > 0 ? name.ToString() : null,
                        fs.Length > 0 ? fs.ToString() : null);
            }
        }
        catch
        {
            // 非本地卷/权限不足等：序列号与卷标均视为不可得
        }
        return (null, null, null);
    }

    /// <summary>SHGetKnownFolderPath 封装；失败返回 null。</summary>
    public static string? GetKnownFolderPath(Guid folderId)
    {
        try
        {
            var hr = SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out var ptr);
            if (hr != 0 || ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>当前进程是否以管理员令牌运行。</summary>
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// 将路径中的 8.3 短名解析为长名（如 PROGRA~1 → Program Files）。
    /// 仅做短名解析，不穿透 junction/symlink；路径不存在或调用失败时原样返回。
    /// 用于 Guard 的防别名二次规范化。
    /// </summary>
    public static string TryGetLongPath(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path))
                return path;
            if (!Directory.Exists(path) && !File.Exists(path))
                return path;

            var sb = new StringBuilder(1024);
            uint len = GetLongPathNameW(path, sb, (uint)sb.Capacity);
            if (len > (uint)sb.Capacity)
            {
                sb = new StringBuilder((int)len);
                len = GetLongPathNameW(path, sb, len);
            }
            return len > 0 && sb.Length > 0 ? sb.ToString() : path;
        }
        catch
        {
            return path;
        }
    }
}
