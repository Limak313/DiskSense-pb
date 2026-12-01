using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DiskSense.Core.Utils;

namespace DiskSense.Core.Native;

/// <summary>USN journal 检查点：JournalId + 上次扫描开始时的 NextUsn。</summary>
public sealed record UsnCheckpoint(long JournalId, long NextUsn);

/// <summary>一条 USN 记录（只保留增量需要的字段；V3/ReFS 记录当前跳过）。</summary>
public sealed record UsnRecord(
    long Usn,
    ulong FileReferenceNumber,
    ulong ParentFileReferenceNumber,
    uint Reason,
    uint FileAttributes,
    string FileName);

/// <summary>USN 原因位（只列增量用到的；完整列表见 Win32 USN_RECORD 文档）。</summary>
public static class UsnReason
{
    /// <summary>一次改名/移动的前半条：旧名字、旧父目录（USN_REASON_RENAME_OLD_NAME = 0x00001000）。</summary>
    public const uint RenameOldName = 0x00001000;
    /// <summary>一次改名/移动的后半条：新名字、新父目录（USN_REASON_RENAME_NEW_NAME = 0x00002000）。</summary>
    public const uint RenameNewName = 0x00002000;
    /// <summary>FILE_ATTRIBUTE_DIRECTORY（USN_RECORD.FileAttributes 里的目录位）。</summary>
    public const uint FileAttributeDirectory = 0x00000010;
}

public enum UsnReadStatus
{
    Ok = 0,
    /// <summary>卷句柄打不开 / 无权限（非管理员）。降级为 mtime 兼容模式。</summary>
    Unavailable,
    /// <summary>该卷没有启用 USN journal（FSCTL_QUERY 返回 ERROR_INVALID_FUNCTION）。</summary>
    JournalMissing,
    /// <summary>JournalId 与基底不一致，或基底检查点早于 FirstUsn（journal 被删/重建/严重截断）。</summary>
    JournalReset,
    /// <summary>积压记录过多（超过上限），无法安全取全变更集。</summary>
    TooManyRecords,
    /// <summary>读取中途失败。</summary>
    Error,
}

public sealed record UsnReadResult(
    UsnReadStatus Status,
    IReadOnlyList<UsnRecord> Records,
    string? Error)
{
    public static UsnReadResult Fail(UsnReadStatus status, string? error = null)
        => new(status, Array.Empty<UsnRecord>(), error);
}

/// <summary>
/// USN journal 只读访问（设计见 docs/设计-MFT-USN增量-v3.md）。
///
/// 安全边界：本组件**只读**（CreateFile 只请求 GENERIC_READ，DeviceIoControl 只用
/// FSCTL_QUERY/READ_USN_JOURNAL），不修改 journal、不删除任何文件；所有失败都以
/// <see cref="UsnReadStatus"/> 返回给调用方降级，绝不抛异常打断扫描。
/// 权限：读取 journal 需要管理员；普通权限下 <see cref="TryOpen"/> 返回 null，调用方走 mtime。
/// </summary>
public sealed class UsnVolume : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FsctlQueryUsnJournal = 0x000900F4;
    private const uint FsctlReadUsnJournal = 0x000900BB;
    private const uint FileIdType = 0;
    private const int MaxRecordsDefault = 1_000_000;
    private const int ReadBufferSize = 1024 * 1024;

    private IntPtr _handle;

    private UsnVolume(IntPtr handle)
    {
        _handle = handle;
    }

    /// <summary>打开卷句柄；失败（无权限/卷不存在）返回 null，调用方降级为 mtime。</summary>
    public static UsnVolume? TryOpen(string volumeRoot)
    {
        try
        {
            var device = ToDevicePath(volumeRoot);
            if (device is null) return null;
            // 先按 GENERIC_READ（FSCTL 文档口径）；普通权限常被拒，再退"仅属性"句柄——
            // 实测非管理员也能查询 journal（fsutil 即如此），读取记录是否放行由内核判定。
            foreach (var access in new[] { GenericRead, FileReadAttributes })
            {
                var handle = CreateFileW(device, access,
                    FileShareRead | FileShareWrite | FileShareDelete,
                    IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                    return new UsnVolume(handle);
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>C:\ → \\.\C:；非本地盘符返回 null。</summary>
    internal static string? ToDevicePath(string volumeRoot)
    {
        var root = volumeRoot.TrimEnd('\\', '/');
        if (root.Length == 2 && char.IsLetter(root[0]) && root[1] == ':')
            return @"\\.\" + root;
        return null;
    }

    /// <summary>查询 journal 当前状态（JournalId / FirstUsn / NextUsn）；失败返回 null。</summary>
    public UsnJournalState? Query()
    {
        if (_handle == IntPtr.Zero) return null;
        var output = new byte[64];
        if (!DeviceIoControl(_handle, FsctlQueryUsnJournal, IntPtr.Zero, 0,
                output, output.Length, out var returned, IntPtr.Zero) || returned < 56)
            return null;
        var journalId = BitConverter.ToUInt64(output, 0);
        var firstUsn = BitConverter.ToInt64(output, 8);
        var nextUsn = BitConverter.ToInt64(output, 16);
        return new UsnJournalState(journalId, firstUsn, nextUsn);
    }

    /// <summary>
    /// 读取 [startUsn, 当前 NextUsn) 的记录。JournalId 不匹配或起点早于 FirstUsn 时
    /// 返回 <see cref="UsnReadStatus.JournalReset"/>（调用方应回退全量）。
    /// </summary>
    public UsnReadResult Read(long startUsn, long expectedJournalId, int maxRecords = MaxRecordsDefault)
    {
        var state = Query();
        if (state is null) return UsnReadResult.Fail(UsnReadStatus.Unavailable, "无法查询 USN journal（权限或文件系统不支持）");
        if (state.JournalId != (ulong)expectedJournalId)
            return UsnReadResult.Fail(UsnReadStatus.JournalReset, $"journal 已重建（基底 {expectedJournalId}，当前 {state.JournalId}）");
        if (startUsn < state.FirstUsn)
            return UsnReadResult.Fail(UsnReadStatus.JournalReset,
                $"基底检查点 {startUsn} 早于 journal 起点 {state.FirstUsn}（journal 被截断）");
        if (startUsn > state.NextUsn)
            return UsnReadResult.Fail(UsnReadStatus.JournalReset,
                $"基底检查点 {startUsn} 晚于当前 NextUsn {state.NextUsn}（卷被回滚或 journal 重建）");
        if (startUsn == state.NextUsn)
            return new UsnReadResult(UsnReadStatus.Ok, Array.Empty<UsnRecord>(), null);

        var records = new List<UsnRecord>();
        var cursor = startUsn;
        var input = new byte[40];
        var output = new byte[ReadBufferSize];

        while (cursor < state.NextUsn)
        {
            BitConverter.GetBytes(cursor).CopyTo(input, 0);
            BitConverter.GetBytes(uint.MaxValue).CopyTo(input, 8);  // ReasonMask：全部原因位
            BitConverter.GetBytes(0u).CopyTo(input, 12);            // ReturnOnlyOnClose
            BitConverter.GetBytes(0UL).CopyTo(input, 16);           // Timeout
            BitConverter.GetBytes(0UL).CopyTo(input, 24);           // BytesToWaitFor
            BitConverter.GetBytes((ulong)expectedJournalId).CopyTo(input, 32);

            if (!DeviceIoControl(_handle, FsctlReadUsnJournal, input, input.Length,
                    output, output.Length, out var returned, IntPtr.Zero) || returned < 8)
            {
                var err = Marshal.GetLastWin32Error();
                return UsnReadResult.Fail(UsnReadStatus.Error, $"FSCTL_READ_USN_JOURNAL 失败（Win32 {err}）");
            }

            var next = BitConverter.ToInt64(output, 0);
            int offset = 8;
            while (offset + 4 <= returned)
            {
                int len = BitConverter.ToInt32(output, offset);
                if (len <= 0 || offset + len > returned) break; // 尾部残片：忽略，下轮从 next 继续
                if (TryParseV2(output, offset, len, out var rec))
                {
                    records.Add(rec);
                    if (records.Count > maxRecords)
                        return UsnReadResult.Fail(UsnReadStatus.TooManyRecords,
                            $"积压记录超过 {maxRecords} 条，无法安全取全变更集");
                }
                offset += len;
            }

            if (next <= cursor) break; // 防御：不再前进就停
            cursor = next;
        }

        return new UsnReadResult(UsnReadStatus.Ok, records, null);
    }

    /// <summary>
    /// 解析 USN_RECORD_V2。布局（60 字节头 + 文件名）：
    /// RecordLength(4) Major(2) Minor(2) FRN(8) ParentFRN(8) Usn(8) TimeStamp(8)
    /// Reason(4) SourceInfo(4) SecurityId(4) Attributes(4) NameLen(2) NameOffset(2)
    /// </summary>
    internal static bool TryParseV2(byte[] buffer, int offset, int recordLength, out UsnRecord record)
    {
        record = null!;
        if (recordLength < 60 || offset + 60 > buffer.Length) return false;
        ushort major = BitConverter.ToUInt16(buffer, offset + 4);
        if (major != 2) return false; // ReFS 的 V3 记录当前不参与（NTFS 恒为 V2）

        ulong frn = BitConverter.ToUInt64(buffer, offset + 8);
        ulong parent = BitConverter.ToUInt64(buffer, offset + 16);
        long usn = BitConverter.ToInt64(buffer, offset + 24);
        uint reason = BitConverter.ToUInt32(buffer, offset + 40);
        uint attrs = BitConverter.ToUInt32(buffer, offset + 52);
        ushort nameLen = BitConverter.ToUInt16(buffer, offset + 56);
        ushort nameOff = BitConverter.ToUInt16(buffer, offset + 58);
        if (nameLen == 0 || nameOff < 60 || offset + nameOff + nameLen > buffer.Length) return false;
        if (nameLen % 2 != 0) return false;

        var name = Encoding.Unicode.GetString(buffer, offset + nameOff, nameLen);
        record = new UsnRecord(usn, frn, parent, reason, attrs, name);
        return true;
    }

    /// <summary>
    /// 用 OpenFileById 把目录的 FRN 解析为展示路径（\\?\C:\x → C:\x）。
    /// 只支持目录（带 FILE_FLAG_BACKUP_SEMANTICS）；对象已删除/无权限时返回 null。
    /// </summary>
    public string? ResolvePath(ulong frn)
    {
        if (_handle == IntPtr.Zero) return null;
        var id = new FileIdDescriptor
        {
            Size = (uint)Marshal.SizeOf<FileIdDescriptor>(),
            Type = FileIdType,
            Low = (long)frn,
            High = 0,
        };
        IntPtr file = IntPtr.Zero;
        try
        {
            file = OpenFileById(_handle, ref id, 0,
                FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, FileFlagBackupSemantics);
            if (file == IntPtr.Zero) return null;
            var sb = new StringBuilder(1024);
            uint len = GetFinalPathNameByHandleW(file, sb, (uint)sb.Capacity, 0);
            if (len == 0) return null;
            if (len >= sb.Capacity)
            {
                sb = new StringBuilder((int)len + 1);
                len = GetFinalPathNameByHandleW(file, sb, (uint)sb.Capacity, 0);
                if (len == 0) return null;
            }
            var display = PathEx.ToDisplayPath(sb.ToString());
            return display.TrimEnd('\\');
        }
        catch
        {
            return null;
        }
        finally
        {
            if (file != IntPtr.Zero) CloseHandle(file);
        }
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdDescriptor
    {
        public uint Size;
        public uint Type;
        public long Low;
        public long High;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr device, uint ioControlCode,
        IntPtr inBuffer, int inBufferSize, byte[] outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr device, uint ioControlCode,
        byte[] inBuffer, int inBufferSize, byte[] outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenFileById(IntPtr volumeHint, ref FileIdDescriptor fileId,
        uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint flagsAndAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr file, StringBuilder path, uint chars, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>journal 当前状态。</summary>
public sealed record UsnJournalState(ulong JournalId, long FirstUsn, long NextUsn);
