using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskSense.Core.Snapshots;
using DiskSense.Core.Utils;

namespace DiskSense.App.ViewModels;

public sealed record SnapshotChangeRowVM(SnapshotDirectoryChange Change, string DisplayPath = "")
{
    public string Key => Change.Key;
    public string Path => Change.Path;
    public string BeforeText => FormatSize(Change.BeforeBytes);
    public string AfterText => FormatSize(Change.AfterBytes);
    public string DeltaText => SizeFormat.Signed(Change.Delta);

    private static string FormatSize(long? size) => size is { } bytes ? SizeFormat.Human(bytes) : "—";
}

public sealed record SnapshotComparisonVM(
    string Period, string Scope, string Summary, string Warnings, string? ParentKey,
    IReadOnlyList<SnapshotChangeRowVM> Rows)
{
    public bool CanGoUp => ParentKey is not null;
    public bool HasWarnings => Warnings.Length > 0;
}

public partial class MainViewModel
{
    private SnapshotComparison? _snapshotComparison;
    private int _snapshotComparisonVersion;

    [ObservableProperty]
    private IReadOnlyList<SnapshotRowVM> _snapshotComparisonCandidates = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompareSnapshotsCommand))]
    private SnapshotRowVM? _compareWithSnapshot;

    [ObservableProperty]
    private string _snapshotComparisonStatus = "选择两份同一扫描根的快照。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSnapshotComparison))]
    private SnapshotComparisonVM? _snapshotComparisonDisplay;

    public bool HasSnapshotComparison => SnapshotComparisonDisplay is not null;

    partial void OnSelectedSnapshotChanged(SnapshotRowVM? value)
    {
        var row = value;
        var previousId = CompareWithSnapshot?.Id;
        SnapshotComparisonCandidates = row?.Scope is not { HasKnownVolume: true } scope ? [] : Snapshots.Where(candidate =>
            candidate.Id != row.Id && candidate.Scope is { } other && scope.Matches(other) &&
            string.Equals(candidate.ScannerVersion, row.ScannerVersion, StringComparison.OrdinalIgnoreCase)).ToArray();

        CompareWithSnapshot = SnapshotComparisonCandidates.FirstOrDefault(candidate => candidate.Id == previousId)
            ?? SnapshotComparisonCandidates.FirstOrDefault(candidate =>
                row is not null && (candidate.CreatedUtc < row.CreatedUtc ||
                    (candidate.CreatedUtc == row.CreatedUtc && candidate.Id < row.Id)))
            ?? SnapshotComparisonCandidates.FirstOrDefault();
        ResetSnapshotComparison();
        CompareSnapshotsCommand.NotifyCanExecuteChanged();
    }

    partial void OnCompareWithSnapshotChanged(SnapshotRowVM? value) => ResetSnapshotComparison();

    private void ResetSnapshotComparison()
    {
        _snapshotComparisonVersion++;
        _snapshotComparison = null;
        SnapshotComparisonDisplay = null;
        SnapshotComparisonStatus = SelectedSnapshot switch
        {
            null => "从列表选中一份快照。",
            { Scope: null } => "这份快照的扫描范围未核验，无法对比。",
            { Scope.HasKnownVolume: false } => "这份快照的卷序列号未核验，无法对比。",
            _ when SnapshotComparisonCandidates.Count == 0 => "暂无同一卷、同一扫描范围和口径的另一份快照。",
            _ => "比较选中行与另一份快照，按创建时间确定先后。",
        };
    }

    private bool CanCompareSnapshots() => SelectedSnapshot is not null && CompareWithSnapshot is not null;

    [RelayCommand(CanExecute = nameof(CanCompareSnapshots))]
    private async Task CompareSnapshotsAsync()
    {
        if (SelectedSnapshot is not { } selected || CompareWithSnapshot is not { } other) return;
        ResetSnapshotComparison();
        var version = _snapshotComparisonVersion;
        SnapshotComparisonStatus = "正在读取两份快照并计算目录变化…";

        try
        {
            var store = _snapshotStore ??= new SnapshotStore();
            var (comparison, frame) = await Task.Run(() =>
            {
                var model = store.Compare(selected.Id, other.Id, selected.RootPath);
                return (model, model.BuildFrame());
            });
            if (version != _snapshotComparisonVersion) return;
            _snapshotComparison = comparison;
            ShowSnapshotComparisonFrame(comparison, frame);
        }
        catch (Exception ex)
        {
            if (version != _snapshotComparisonVersion) return;
            SnapshotComparisonStatus = $"无法对比快照。{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenComparedDirectoryAsync(string? key)
    {
        if (_snapshotComparison is not { } comparison || key is null) return;
        var version = _snapshotComparisonVersion;
        SnapshotComparisonStatus = "正在计算该目录的变化…";
        try
        {
            var frame = await Task.Run(() => comparison.BuildFrame(key));
            if (version == _snapshotComparisonVersion) ShowSnapshotComparisonFrame(comparison, frame);
        }
        catch (Exception ex)
        {
            if (version == _snapshotComparisonVersion) SnapshotComparisonStatus = $"无法打开目录。{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task VerifyComparedVolumeAsync()
    {
        if (IsBusy || SelectedSnapshot is not { } snapshot) return;
        var root = Path.GetPathRoot(snapshot.RootPath);
        var volume = Volumes.FirstOrDefault(item => string.Equals(item.Name, root, StringComparison.OrdinalIgnoreCase));
        if (volume is null)
        {
            SnapshotComparisonStatus = "该快照所属卷当前不可用，请连接后再复核。";
            return;
        }
        SelectedVolume = volume;
        var progress = $"正在全量复核 {volume.Name}…";
        SnapshotComparisonStatus = progress;
        await RunScanAsync(forceFull: true);
        if (SnapshotComparisonStatus == progress) SnapshotComparisonStatus = StatusText;
    }

    private void ShowSnapshotComparisonFrame(SnapshotComparison comparison, SnapshotComparisonFrame frame)
    {
        var scope = new SnapshotChangeRowVM(frame.Scope);
        var period = $"#{comparison.BeforeId} {comparison.BeforeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} → " +
                     $"#{comparison.AfterId} {comparison.AfterUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        var summary = $"估算占用 {scope.BeforeText} → {scope.AfterText}，净变化 {scope.DeltaText}";

        var prefixLength = frame.Scope.Key.Length == 0 ? 0 : frame.Scope.Key.Length + 1;
        SnapshotComparisonDisplay = new SnapshotComparisonVM(
            period, scope.Path, summary, string.Join("\n", comparison.Warnings), frame.ParentKey,
            frame.Changes.Select(change => new SnapshotChangeRowVM(change, change.Key[prefixLength..])).ToArray());
        SnapshotComparisonStatus = frame.Changes.Count == 0
            ? "该范围内没有子目录的估算占用发生变化。"
            : $"增长 {frame.GrowthCount:N0} 个目录，减少 {frame.ShrinkCount:N0} 个目录" +
              (frame.GrowthCount > SnapshotComparison.LimitPerDirection ||
               frame.ShrinkCount > SnapshotComparison.LimitPerDirection
                  ? $"，各显示变化最大的 {SnapshotComparison.LimitPerDirection} 项。" : "。");
    }
}
