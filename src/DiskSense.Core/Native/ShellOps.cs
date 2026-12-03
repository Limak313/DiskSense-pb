using System.Runtime.InteropServices;

namespace DiskSense.Core.Native;

public static partial class ShellOps
{
    // ---- SHFileOperation（回收站删除） ----

    private const uint FO_DELETE = 3;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_NO_CONNECTED_ELEMENTS = 0x2000;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;   // 双 NUL 结尾的路径列表，手动封送
        public IntPtr pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    /// <summary>
    /// 将单个文件/目录移入回收站。
    /// 返回 0 表示成功；非 0 为 DE_* 错误码。 aborted=true 表示操作被中止。
    /// 注意：SHFileOperation 不支持 \\?\ 长路径，调用方需先做长度检查。
    /// </summary>
    public static (int Result, bool Aborted) DeleteToRecycleBin(string path)
    {
        var pFrom = IntPtr.Zero;
        try
        {
            // 路径 + 两个 NUL（字符串封送自带一个结尾 NUL，再补一个）
            pFrom = Marshal.StringToCoTaskMemUni(path + "\0");
            var op = new SHFILEOPSTRUCTW
            {
                wFunc = FO_DELETE,
                pFrom = pFrom,
                pTo = IntPtr.Zero,
                // 跳过常规回收确认。Shell 若要永久删除，须另行询问用户。
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI |
                         FOF_NO_CONNECTED_ELEMENTS | FOF_WANTNUKEWARNING,
            };
            int ret = SHFileOperationW(ref op);
            return (ret, op.fAnyOperationsAborted != 0);
        }
        finally
        {
            if (pFrom != IntPtr.Zero) Marshal.FreeCoTaskMem(pFrom);
        }
    }

    // ---- SHEmptyRecycleBin（清空回收站） ----

    private const uint SHERB_NOCONFIRMATION = 0x1;
    private const uint SHERB_NOPROGRESSUI = 0x2;
    private const uint SHERB_NOSOUND = 0x4;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct SHQUERYRBINFO
    {
        public uint Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? root, ref SHQUERYRBINFO info);

    internal static (int Result, long Items) QueryRecycleBin()
    {
        var info = new SHQUERYRBINFO { Size = (uint)Marshal.SizeOf<SHQUERYRBINFO>() };
        var result = SHQueryRecycleBinW(null, ref info);
        return (result, info.Items);
    }

    internal static int EmptyRecycleBin() =>
        SHEmptyRecycleBinW(IntPtr.Zero, null,
            SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
}
