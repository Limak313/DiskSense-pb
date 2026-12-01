using System.Runtime.InteropServices;
using DiskSense.Core.Utils;
using Microsoft.Win32.SafeHandles;

namespace DiskSense.Core.Native;

/// <summary>从同一个文件句柄读取分配量和标识，全程只请求文件属性。</summary>
internal static class FileAllocation
{
    private const uint ReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    private const uint OpenNoRecall = 0x00100000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int StandardInfo = 1;
    private const int CompressionInfo = 8;
    private const int AttributeTagInfo = 9;
    private const int IdInfo = 18;

    internal readonly record struct Identity(ulong VolumeSerial, ulong Low, ulong High);
    internal readonly record struct Allocation(long LogicalBytes, long AllocatedBytes, Identity? HardLinkId);

    internal static bool TryRead(string path, out Allocation allocation)
    {
        allocation = default;
        using var file = CreateFileW(PathEx.ToExtendedPath(path), ReadAttributes,
            FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting, OpenNoRecall | OpenReparsePoint,
            IntPtr.Zero);
        if (file.IsInvalid ||
            !GetFileInformationByHandleEx(file, StandardInfo, out Standard standard, Marshal.SizeOf<Standard>()) ||
            standard.Directory != 0 || standard.DeletePending != 0 || standard.NumberOfLinks == 0)
            return false;

        // 枚举后文件可能已被替换，以句柄上的属性为准。
        if (!GetFileInformationByHandleEx(file, AttributeTagInfo,
            out AttributeTag tag, Marshal.SizeOf<AttributeTag>()) ||
            IsExcluded((FileAttributes)tag.Attributes))
            return false;

        long bytes = standard.AllocationSize;
        var attributes = (FileAttributes)tag.Attributes;
        if ((attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
        {
            if (!GetFileInformationByHandleEx(file, CompressionInfo, out Compression compressed, Marshal.SizeOf<Compression>()))
                return false;
            bytes = compressed.CompressedFileSize;
        }

        Identity? identity = null;
        if (standard.NumberOfLinks > 1)
        {
            if (!GetFileInformationByHandleEx(file, IdInfo, out FileId id, Marshal.SizeOf<FileId>()) ||
                (id.Low == 0 && id.High == 0))
                return false;
            identity = new Identity(id.VolumeSerial, id.Low, id.High);
        }

        if (bytes < 0 || standard.EndOfFile < 0)
            return false;
        allocation = new Allocation(standard.EndOfFile, bytes, identity);
        return true;
    }

    internal static bool IsExcluded(FileAttributes attributes) =>
        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributesEx.RecallMask)) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Standard
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct Compression
    {
        public long CompressedFileSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public uint Attributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId
    {
        public ulong VolumeSerial;
        public ulong Low;
        public ulong High;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out Standard info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTag info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out Compression info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileId info, int size);
}
