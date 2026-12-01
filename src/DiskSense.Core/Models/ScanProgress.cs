namespace DiskSense.Core.Models;

public sealed record ScanProgress(
    long DirsScanned,
    long FilesSeen,
    long LogicalBytesSeen,
    string? CurrentPath);
