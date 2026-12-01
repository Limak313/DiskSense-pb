using DiskSense.Core.Scanning;

namespace DiskSense.Core.Snapshots;

/// <summary>快照头和目录树根共同确认的扫描范围，以及采集时的卷序列号。</summary>
public sealed record SnapshotScope(string RootPath, string? VolumeSerial)
{
    public bool HasKnownVolume => !string.IsNullOrWhiteSpace(VolumeSerial);

    public bool MatchesPath(string rootPath) => RootPath.Equals(rootPath, StringComparison.OrdinalIgnoreCase);

    public bool MatchesVolume(string? volumeSerial)
        => HasKnownVolume && VolumeSerial!.Equals(volumeSerial, StringComparison.OrdinalIgnoreCase);

    public bool Matches(SnapshotScope other) => MatchesPath(other.RootPath) && MatchesVolume(other.VolumeSerial);

    internal static SnapshotScope? Read(string headerPath, string? treeRootPath, string? volumeSerial)
    {
        var root = ScanRoot.StoredPath(headerPath);
        return root is not null && root.Equals(ScanRoot.StoredPath(treeRootPath), StringComparison.OrdinalIgnoreCase)
            ? new SnapshotScope(root, volumeSerial) : null;
    }
}
