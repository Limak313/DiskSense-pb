using Microsoft.Win32;

namespace DiskSense.Core.Classification;

/// <summary>
/// 常用系统路径快照（进程生命周期内不变，解析一次）。
/// </summary>
public sealed class KnownPaths
{
    public required string SystemRoot { get; init; }      // C:\Windows
    public required string UserProfile { get; init; }     // C:\Users\xxx
    public required string ProgramFiles { get; init; }
    public required string ProgramFilesX86 { get; init; }
    public required string ProgramData { get; init; }
    public required string LocalAppData { get; init; }
    public required string RoamingAppData { get; init; }
    public required string Desktop { get; init; }
    public required string Documents { get; init; }
    public required string Pictures { get; init; }
    public required string Videos { get; init; }
    public required string Music { get; init; }
    public required string Downloads { get; init; }
    public string? OneDrive { get; init; }

    public static KnownPaths Resolve()
    {
        string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f) is { Length: > 0 } s ? s : "";
        return new KnownPaths
        {
            SystemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows) is { Length: > 0 } w ? w : @"C:\Windows",
            UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ProgramFiles = F(Environment.SpecialFolder.ProgramFiles),
            ProgramFilesX86 = F(Environment.SpecialFolder.ProgramFilesX86),
            ProgramData = F(Environment.SpecialFolder.CommonApplicationData),
            LocalAppData = F(Environment.SpecialFolder.LocalApplicationData),
            RoamingAppData = F(Environment.SpecialFolder.ApplicationData),
            Desktop = F(Environment.SpecialFolder.Desktop),
            Documents = F(Environment.SpecialFolder.MyDocuments),
            Pictures = F(Environment.SpecialFolder.MyPictures),
            Videos = F(Environment.SpecialFolder.MyVideos),
            Music = F(Environment.SpecialFolder.MyMusic),
            Downloads = GetDownloadsFolder(),
            OneDrive = Environment.GetEnvironmentVariable("OneDrive")
                       ?? Environment.GetEnvironmentVariable("OneDriveConsumer"),
        };
    }

    private static string GetDownloadsFolder()
    {
        // Downloads 不在 Environment.SpecialFolder 中，走 SHGetKnownFolderPath
        var p = Native.NativeMethods.GetKnownFolderPath(
            new Guid("374DE290-123F-4565-9164-39C4925E467B"));
        return p ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}
