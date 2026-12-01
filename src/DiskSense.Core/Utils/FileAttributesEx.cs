namespace DiskSense.Core.Utils;

/// <summary>FindFirstFile 级别才能拿到的属性位（.NET FileAttributes 枚举未覆盖）。</summary>
public static class FileAttributesEx
{
    /// <summary>打开即触发召回（云占位符）。</summary>
    public const System.IO.FileAttributes RecallOnOpen = (System.IO.FileAttributes)0x00040000;

    /// <summary>读数据即触发召回（OneDrive 按需文件的常见形态）。</summary>
    public const System.IO.FileAttributes RecallOnDataAccess = (System.IO.FileAttributes)0x00400000;

    public const System.IO.FileAttributes RecallMask = RecallOnOpen | RecallOnDataAccess;

    public static bool IsCloudPlaceholder(this System.IO.FileAttributes attrs)
        => (attrs & RecallMask) != 0;
}
