namespace DiskSense.Core.Classification;

public enum FileCategory
{
    System,
    AppData,
    Personal,
    DevCache,
    Other,
}

public sealed record CategoryStat(long LogicalSize, long AllocatedSize, long Files, long Dirs);

public static class FileCategoryText
{
    public static string Of(FileCategory c) => c switch
    {
        FileCategory.System => "系统文件",
        FileCategory.AppData => "应用数据",
        FileCategory.Personal => "个人文件",
        FileCategory.DevCache => "开发缓存",
        _ => "其他",
    };
}
