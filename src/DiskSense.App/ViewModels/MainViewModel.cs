using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskSense.Core.Cleanup;
using DiskSense.Core.Classification;
using DiskSense.Core.Models;
using DiskSense.Core.Native;
using DiskSense.Core.Rules;
using DiskSense.Core.Scanning;
using DiskSense.Core.Snapshots;
using DiskSense.Core.Updates;
using DiskSense.Core.Utils;
using DiskSense.Core.Visualization;

namespace DiskSense.App.ViewModels;

/// <summary>
/// 一次通知的集合：目录树一批 2k 节点只触发一次 Reset，
/// 避免 2k 次 CollectionChanged 把 WPF 的虚拟化面板反复测量。
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        var list = items as IList<T> ?? items.ToList();
        if (list.Count == 0) return;
        CheckReentrancy();
        foreach (var item in list) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>目录树节点 VM：子节点在展开时按体积降序懒加载，排序放后台、每批 2k 回 UI。</summary>
public partial class DirNodeVM : ObservableObject
{
    private const int MaxChildren = 20_000;
    private const int BatchSize = 2_000;

    private static readonly DirNode DummyNode = new() { Name = "…", Path = "" };
    private readonly DirNode _node;
    private bool _loaded;
    private bool _loading;

    public DirNodeVM(DirNode node)
    {
        _node = node;
        // 有可展开子目录时先放一个占位节点，保证出现展开箭头
        if (_node.Children.Any(c => !c.IsReparsePoint))
            DisplayChildren.Add(new DirNodeVM(DummyNode));
    }

    public string Name => string.IsNullOrEmpty(_node.Name) ? _node.Path : _node.Name;
    public string SizeText => SizeFormat.Human(_node.AllocatedSize);
    public string? AllocationPath => !_node.IsReparsePoint && Path.IsPathFullyQualified(_node.Path) ? _node.Path : null;
    public long EstimatedAllocatedBytes => _node.AllocatedSize;
    public string Flags =>
        (_node.IsReparsePoint ? "[链接] " : "") +
        (_node.IsInaccessible ? "[部分不可访问] " : "") +
        (_node.HasCloudPlaceholders ? "[含云占位符]" : "");

    public RangeObservableCollection<DirNodeVM> DisplayChildren { get; } = new();

    /// <summary>展开时调用：大目录的排序与 VM 构造都不占 UI 线程，每 2k 节点提交一批。</summary>
    public async Task LoadChildrenAsync()
    {
        if (_loaded || _loading) return;
        _loading = true;
        try
        {
            var ordered = await Task.Run(() => _node.Children
                .Where(c => !c.IsReparsePoint)
                .OrderByDescending(c => c.AllocatedSize)
                .Take(MaxChildren)
                .ToList());

            DisplayChildren.Clear();
            for (var offset = 0; offset < ordered.Count; offset += BatchSize)
            {
                var end = Math.Min(ordered.Count, offset + BatchSize);
                var batch = await Task.Run(() => ordered
                    .Skip(offset)
                    .Take(end - offset)
                    .Select(c => new DirNodeVM(c))
                    .ToList());
                DisplayChildren.AddRange(batch);
                if (end < ordered.Count)
                    await YieldToUiAsync();
            }
            _loaded = true;
        }
        finally
        {
            _loading = false;
        }
    }

    private static async Task YieldToUiAsync()
    {
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        else
            await Task.Yield();
    }
}

/// <summary>清理建议条目 VM。</summary>
public partial class SuggestionVM : ObservableObject
{
    public required RuleEvaluation Evaluation { get; init; }

    [ObservableProperty]
    private bool _isChosen;

    public CleanupRule Rule => Evaluation.Rule;
    public string Title => Rule.Title;
    public string Id => Rule.Id;
    public string SizeText => Evaluation.EstimatedSizeText;
    public string FilesText => Evaluation.FileCount > 0 ? SizeFormat.Count(Evaluation.FileCount) : "";
    public string MethodText => Rule.Kind switch
    {
        RuleAction.Recycle => "回收站",
        RuleAction.Permanent => "永久删除，不可恢复",
        RuleAction.EmptyRecycleBin => "清空回收站，不可恢复",
        RuleAction.Command => "官方命令",
        _ => "?",
    };
    public string RiskText => Rule.Risk switch
    {
        RiskLevel.Safe => "安全",
        RiskLevel.Cautious => "谨慎",
        _ => "高危",
    };
    public string Description => Rule.Description +
        (Evaluation.Warnings.Count > 0 ? "　⚠ " + string.Join("；", Evaluation.Warnings) : "");
    public bool IsPerFile => Rule.PerFile;
    public ObservableCollection<InstallerFileVM> Files { get; } = new();
    public string FilesHeaderText => IsPerFile
        ? $"找到 {Files.Count} 个安装包——逐个勾选要移入回收站的（默认全不选）"
        : "";
    public List<InstallerFileVM> ChosenFiles => Files.Where(f => f.IsChosen).ToList();
    public bool Executable =>
        Evaluation.SkippedReasons.Count == 0 &&
        (Rule.PerFile
            ? Files.Count > 0
            : Evaluation.HasCleanupCandidates || Evaluation.EstimateRequiresElevation ||
                Rule.Kind is RuleAction.EmptyRecycleBin or RuleAction.Command);
}

/// <summary>PerFile 规则的文件条目 VM（默认不勾选，由用户逐个决定）。</summary>
public partial class InstallerFileVM : ObservableObject
{
    public required string FullPath { get; init; }
    public long Bytes { get; init; }
    public DateTime ModifiedUtc { get; init; }

    [ObservableProperty]
    private bool _isChosen;

    public string Name => System.IO.Path.GetFileName(FullPath);
    public string SizeText => SizeFormat.Human(Bytes);
    public string ModifiedText => ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd");
}

/// <summary>分类归因条目 VM。</summary>
public record CategoryRow(string Name, string SizeText, string PercentText, double BarWidth);

/// <summary>简单两列文本行（WPF 绑定需要属性，不能用元组字段）。</summary>
public record TextRow(string Title, string Value);

/// <summary>快照管理页的一行（DTO，不在 UI 线程读库）。</summary>
public sealed record SnapshotRowVM(
    long Id,
    DateTime CreatedUtc,
    string Kind,
    string RootPath,
    int ChainDepth,
    long? BaseSnapshotId,
    long TotalAllocated,
    long FileCount,
    long DirCount,
    string ScannerVersion,
    SnapshotScope? Scope)
{
    public string IdText => $"#{Id}";
    public string CreatedText => CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string ComparisonLabel => $"#{Id}  {CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
    public string KindText => Scope is null ? "范围未核验" : Kind != "incremental"
        ? "全量"
        : BaseSnapshotId is { } baseId ? $"增量（基底 #{baseId}）" : "增量（基底缺失）";
    public string SizeText => SizeFormat.Human(TotalAllocated);
    public string FilesText => SizeFormat.Count(FileCount);
    public string DirsText => SizeFormat.Count(DirCount);
    public string ChainText => ChainDepth == 0 ? "—" : ChainDepth.ToString();
}

/// <summary>
/// 主视图模型。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _cleanupCts;
    private KnownPaths? _known;
    private SnapshotStore? _snapshotStore;
    // 空间地图：根节点用于「回到卷根」，焦点节点用于下钻；子节点表按路径索引便于命中下钻目标
    private DirNode? _treemapRoot;
    private DirNode? _treemapFocus;
    private IReadOnlyDictionary<string, DirNode> _treemapChildren = new Dictionary<string, DirNode>();
    private int _treemapNavVersion;

    public ObservableCollection<VolumeInfo> Volumes { get; } = new();
    public ObservableCollection<SuggestionVM> Suggestions { get; } = new();
    public ObservableCollection<CategoryRow> CategoryRows { get; } = new();
    public ObservableCollection<TextRow> PersonalDirs { get; } = new();
    public ObservableCollection<TextRow> PersonalFiles { get; } = new();
    public ObservableCollection<AppUsage> Apps { get; } = new();
    public ObservableCollection<DirNodeVM> TreeRoots { get; } = new();

    /// <summary>空间地图当前层的色块（面积权重 = 占用大小）。</summary>
    [ObservableProperty]
    private IReadOnlyList<TreemapCell> _treemapCells = [];

    /// <summary>当前焦点路径的面包屑（「C:\ › Users › Example」）。</summary>
    [ObservableProperty]
    private string _treemapPathText = "";

    [ObservableProperty]
    private string _treemapSummary = "";

    [ObservableProperty]
    private bool _canTreemapUp;

    /// <summary>空间地图正在后台计算当前层布局（用于状态提示/禁用重复下钻）。</summary>
    [ObservableProperty]
    private bool _isTreemapBusy;

    [ObservableProperty]
    private VolumeInfo? _selectedVolume;

    [ObservableProperty]
    private string _statusText = "选择要分析的卷，然后点击「扫描」";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _scanSummary = "";

    [ObservableProperty]
    private string _cleanSummary = "";

    // ---------- 清理失败重试（v1.2） ----------

    /// <summary>上一次清理是否留下了可重试的失败项（不含"已不存在"）。</summary>
    [ObservableProperty]
    private bool _hasCleanupFailures;

    /// <summary>是否有任何失败行（含"已不存在"）；失败面板显示与导出用这个。</summary>
    [ObservableProperty]
    private bool _hasAnyCleanupFailure;

    [ObservableProperty]
    private string _retryFailuresText = "重试失败项";

    /// <summary>最近一次导出 CSV 的提示（路径），无导出时为空。</summary>
    [ObservableProperty]
    private string _cleanupFailureExportHint = "";

    /// <summary>待重试的失败项，按规则分组（规则对象 + 该规则下失败/未删掉的路径）。</summary>
    private readonly List<FailedRetryGroup> _failedGroups = new();

    private sealed record FailedRetryGroup(CleanupRule Rule, HashSet<string> Paths);

    /// <summary>最近一次清理/重试留下的失败项（明细面板的数据源，单条重试时就地增删）。</summary>
    private List<CleanupItemResult> _lastFailures = new();

    /// <summary>上次清理/重试没删掉的项，逐条列在清理页底部（只在有失败项时出现）。</summary>
    public ObservableCollection<CleanupFailureRowVM> CleanupFailures { get; } = new();

    [ObservableProperty]
    private string _cleanupFailureHeader = "";

    /// <summary>
    /// 失败明细的一行：完整路径（供复制/定位）、省略显示的路径、原因、大小、是否值得再试
    /// （"已不存在"的不再重试，但仍列出，免得用户以为漏了）。
    /// </summary>
    public sealed record CleanupFailureRowVM(
        string Path, string DisplayPath, string ReasonText, string SizeText, bool Retryable);

    /// <summary>状态栏快照提示（如「上次扫描: 3 小时前（快照 #5）」），无快照时为空。</summary>
    [ObservableProperty]
    private string _snapshotHint = "";

    [ObservableProperty]
    private string _scanDetail = "";

    [ObservableProperty]
    private bool _hasSnapshotHint;

    // ---------- 快照管理页（v1.1） ----------

    public ObservableCollection<SnapshotRowVM> Snapshots { get; } = new();

    [ObservableProperty]
    private SnapshotRowVM? _selectedSnapshot;

    [ObservableProperty]
    private string _snapshotPageSummary = "点「刷新」读取快照库";

    // ---------- 设置页（迭代 3 C1） ----------

    [ObservableProperty]
    private bool _autoSnapshotEnabled = true;

    [ObservableProperty]
    private bool _incrementalRescanEnabled = true;

    [ObservableProperty]
    private bool _collectFileRecordsEnabled = true;

    /// <summary>设置页按毫秒输入；写回 AppSettings 时换算成秒并夹取到 10–2000ms。</summary>
    [ObservableProperty]
    private double _mtimeToleranceMs = ScanTuning.DefaultMtimeToleranceSeconds * 1000;

    [ObservableProperty]
    private string _settingsStatus = "";

    /// <summary>设置页状态文字颜色（成功绿、失败红）。WPF 可直接从字符串转 Brush。</summary>
    [ObservableProperty]
    private string _settingsStatusBrush = "#059669";

    [ObservableProperty]
    private string _settingsLoadWarning = "";

    // ---------- 更新检查（迭代 4 D2） ----------

    [ObservableProperty]
    private bool _checkUpdatesOnStartupEnabled = true;

    [ObservableProperty]
    private bool _hasUpdate;

    [ObservableProperty]
    private string _updateButtonText = "";

    [ObservableProperty]
    private string _updateCheckStatus = "";

    [ObservableProperty]
    private bool _isCheckingUpdate;

    private string? _latestReleaseUrl;

    public string CurrentVersionText => BuildVersion.LocalBuildId is { } id
        ? $"当前版本 {CurrentVersion} · 本机构建 {id}"
        : $"当前版本 {CurrentVersion}";

    private static string CurrentVersion
    {
        get
        {
            // 验收钩子：模拟旧版启动（不改程序集版本）
            var overridden = Environment.GetEnvironmentVariable("DISKSENSE_VERSION_OVERRIDE");
            if (!string.IsNullOrWhiteSpace(overridden)) return overridden.Trim();
            return BuildVersion.ReleaseVersion;
        }
    }

    public string SettingsFilePath => Services.AppSettings.FilePath;
    public string AuditDirectory => AuditLog.AuditDir;

    [RelayCommand]
    private async Task Loaded()
    {
        Volumes.Clear();
        foreach (var v in VolumeService.GetVolumes().Where(v => v.CanScan))
            Volumes.Add(v);
        SelectedVolume = Volumes.FirstOrDefault();
        LoadSettingsIntoForm();
        if (CheckUpdatesOnStartupEnabled)
            _ = CheckUpdateSilentlyAsync();
        await RefreshSnapshotHintAsync();
        await RefreshSnapshotsAsync();
    }

    private async Task CheckUpdateSilentlyAsync()
    {
        try
        {
            var result = await UpdateChecker.CheckAsync(CurrentVersion);
            ApplyUpdateResult(result, showStatus: false);
        }
        catch (Exception ex)
        {
            // 更新检查失败不能影响启动；静默丢弃
            Debug.WriteLine($"更新检查失败: {ex.Message}");
        }
    }

    private void ApplyUpdateResult(UpdateCheckResult result, bool showStatus)
    {
        if (result.Error is not null)
        {
            if (showStatus) UpdateCheckStatus = $"检查失败（不影响使用）：{result.Error}";
            return;
        }

        HasUpdate = result.HasUpdate;
        _latestReleaseUrl = result.HasUpdate ? result.ReleaseUrl : null;
        UpdateButtonText = result.HasUpdate ? $"有新版本 v{result.LatestVersion}" : "";

        if (result.HasUpdate)
            UpdateCheckStatus = $"发现新版本 v{result.LatestVersion}（当前 {CurrentVersion}）";
        else
            UpdateCheckStatus = $"已是最新版本（{CurrentVersion}）";
    }

    [RelayCommand]
    private async Task CheckUpdate()
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        UpdateCheckStatus = "正在检查 GitHub Release…";
        try
        {
            var result = await UpdateChecker.CheckAsync(CurrentVersion);
            ApplyUpdateResult(result, showStatus: true);
        }
        catch (Exception ex)
        {
            UpdateCheckStatus = $"检查失败（不影响使用）：{ex.Message}";
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenUpdatePage()
    {
        if (string.IsNullOrWhiteSpace(_latestReleaseUrl))
        {
            UpdateCheckStatus = "还没有可打开的新版本页面";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = _latestReleaseUrl, UseShellExecute = true });
            UpdateCheckStatus = $"已打开 Release 页面：{_latestReleaseUrl}";
        }
        catch (Exception ex)
        {
            UpdateCheckStatus = $"打开 Release 页面失败：{ex.Message}";
        }
    }

    private void LoadSettingsIntoForm()
    {
        var settings = Services.AppSettings.Current;
        AutoSnapshotEnabled = settings.AutoSnapshot;
        IncrementalRescanEnabled = settings.IncrementalRescan;
        CollectFileRecordsEnabled = settings.CollectFileRecords;
        MtimeToleranceMs = settings.MtimeToleranceSeconds * 1000;
        CheckUpdatesOnStartupEnabled = settings.CheckUpdatesOnStartup;
        SettingsLoadWarning = Services.AppSettings.LastLoadWarning ?? "";
    }

    [RelayCommand]
    private void SaveSettings()
    {
        var settings = Services.AppSettings.Current;
        var typedMs = MtimeToleranceMs;
        var oldAuto = settings.AutoSnapshot;
        var oldIncremental = settings.IncrementalRescan;
        var oldLedger = settings.CollectFileRecords;
        var oldTolerance = settings.MtimeToleranceSeconds;
        var oldCheckUpdates = settings.CheckUpdatesOnStartup;
        settings.AutoSnapshot = AutoSnapshotEnabled;
        settings.IncrementalRescan = IncrementalRescanEnabled;
        settings.CollectFileRecords = CollectFileRecordsEnabled;
        settings.MtimeToleranceSeconds = typedMs / 1000.0;
        settings.CheckUpdatesOnStartup = CheckUpdatesOnStartupEnabled;
        var clampedMs = settings.MtimeToleranceSeconds * 1000;
        MtimeToleranceMs = clampedMs;

        if (settings.TrySave(out var error))
        {
            SettingsLoadWarning = "";
            SettingsStatusBrush = "#059669";
            SettingsStatus = !double.IsFinite(typedMs) || Math.Abs(clampedMs - typedMs) > 0.01
                ? $"已保存；容差已夹取到 {clampedMs:F0}ms"
                : "设置已保存";
        }
        else
        {
            // 写盘失败就回滚内存值，避免"界面已改、实际扫描用未落盘配置"
            settings.AutoSnapshot = oldAuto;
            settings.IncrementalRescan = oldIncremental;
            settings.CollectFileRecords = oldLedger;
            settings.MtimeToleranceSeconds = oldTolerance;
            settings.CheckUpdatesOnStartup = oldCheckUpdates;
            LoadSettingsIntoForm();
            SettingsStatusBrush = "#B91C1C";
            SettingsStatus = error ?? "设置写入失败";
        }
    }

    [RelayCommand]
    private void ResetSettings()
    {
        var defaults = new Services.AppSettings();
        AutoSnapshotEnabled = defaults.AutoSnapshot;
        IncrementalRescanEnabled = defaults.IncrementalRescan;
        CollectFileRecordsEnabled = defaults.CollectFileRecords;
        MtimeToleranceMs = defaults.MtimeToleranceSeconds * 1000;
        CheckUpdatesOnStartupEnabled = defaults.CheckUpdatesOnStartup;
        SettingsStatusBrush = "#4B5563";
        SettingsStatus = "已恢复默认值，待保存";
    }

    [RelayCommand]
    private void OpenSettingsFile()
    {
        try
        {
            var settings = Services.AppSettings.Current;
            if (!File.Exists(Services.AppSettings.FilePath) && !settings.TrySave(out var error))
            {
                SettingsStatusBrush = "#B91C1C";
                SettingsStatus = error ?? "设置文件创建失败";
                return;
            }
            OpenInShell(Services.AppSettings.FilePath, "设置文件");
        }
        catch (Exception ex)
        {
            SettingsStatusBrush = "#B91C1C";
            SettingsStatus = $"打开设置文件失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenAuditDirectory()
    {
        try
        {
            Directory.CreateDirectory(AuditLog.AuditDir);
            OpenInShell(AuditLog.AuditDir, "审计目录");
        }
        catch (Exception ex)
        {
            SettingsStatusBrush = "#B91C1C";
            SettingsStatus = $"打开审计目录失败：{ex.Message}";
        }
    }

    private void OpenInShell(string path, string what)
    {
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        SettingsStatusBrush = "#059669";
        SettingsStatus = $"已打开{what}：{path}";
    }

    partial void OnSelectedVolumeChanged(VolumeInfo? value) => _ = RefreshSnapshotHintAsync();

    private bool CanCancelScan() => (_scanCts ?? _cleanupCts) is { IsCancellationRequested: false };

    [RelayCommand(CanExecute = nameof(CanCancelScan))]
    private void CancelScan()
    {
        if (!CanCancelScan()) return;
        StatusText = _cleanupCts is not null ? "正在停止清理…" : "正在取消…";
        (_scanCts ?? _cleanupCts)!.Cancel();
        CancelScanCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task ScanAsync() => RunScanAsync(forceFull: false);

    /// <summary>跳过增量，完整重扫（B7 链漂移兑底入口）。</summary>
    [RelayCommand]
    private Task ForceFullScanAsync() => RunScanAsync(forceFull: true);

    private async Task RunScanAsync(bool forceFull)
    {
        if (SelectedVolume is null || IsBusy) return;
        IsBusy = true;
        using var cts = new CancellationTokenSource();
        _scanCts = cts;
        var ct = cts.Token;
        CancelScanCommand.NotifyCanExecuteChanged();
        Suggestions.Clear();
        CategoryRows.Clear();
        PersonalDirs.Clear();
        PersonalFiles.Clear();
        Apps.Clear();
        TreeRoots.Clear();
        TreemapCells = [];
        TreemapPathText = "";
        TreemapSummary = "";
        CanTreemapUp = false;
        _treemapRoot = null;
        _treemapFocus = null;
        OnPropertyChanged(nameof(TreemapFocus));
        _treemapChildren = new Dictionary<string, DirNode>();
        _treemapNavVersion++;
        IsTreemapBusy = false;
        ScanSummary = "";
        ScanDetail = "";
        CleanSummary = "";

        var volume = SelectedVolume;
        var settings = Services.AppSettings.Current;
        var scanOptions = new ScanOptions
        {
            MtimeToleranceSeconds = settings.MtimeToleranceSeconds,
        };
        List<FileRecord>? ledgerRecords = null;
        if (settings.CollectFileRecords)
        {
            ledgerRecords = [];
            scanOptions.FileSink = new FileRecordBuffer(ledgerRecords); // 增量基底资格要求流水
        }
        bool scanProgressEnabled = true;
        var progress = new Progress<ScanProgress>(p =>
        {
            if (scanProgressEnabled && _scanCts == cts && !ct.IsCancellationRequested)
                StatusText = $"扫描中: {SizeFormat.Count(p.DirsScanned)} 目录 / {SizeFormat.Count(p.FilesSeen)} 文件 / {SizeFormat.Human(p.LogicalBytesSeen)}";
        });

        try
        {
            StatusText = "正在准备扫描…";
            // 检查点取在扫描开始前，避免漏掉扫描过程中发生的变更。
            var usnCheckpoint = await Task.Run(() => SnapshotStore.TryGetUsnCheckpoint(volume.Name), ct);
            SnapshotStore.SnapshotIncrementalResult? incrementalResult = null;
            string? snapshotIssue = null;
            if (!forceFull && settings.IncrementalRescan)
            {
                var store = _snapshotStore ??= new SnapshotStore();
                try
                {
                    var attempt = await Task.Run(() =>
                        store.TryIncrementalRescanDetailed(volume.Name, scanOptions, ct, progress), ct);
                    ct.ThrowIfCancellationRequested();
                    incrementalResult = attempt.Result;
                    if (incrementalResult is null)
                    {
                        var why = SnapshotStore.DescribeFallback(attempt.FallbackReason);
                        StatusText = $"无合格增量基底（{why}），执行全量扫描…";
                    }
                }
                catch (SnapshotSchemaException ex)
                {
                    snapshotIssue = ex.Message;
                    StatusText = "快照库不可用，执行全量扫描…";
                }
            }
            var result = incrementalResult?.Result
                ?? await Task.Run(() => new Scanner().Scan(volume.Name, scanOptions, ct, progress), ct);
            scanProgressEnabled = false;
            ct.ThrowIfCancellationRequested();
            var incremental = incrementalResult is not null;
            var compatibleIncremental = incrementalResult?.Diagnostics?.UsnMode == "compat";

            _known ??= KnownPaths.Resolve();
            ScanSummary = (compatibleIncremental ? $"［{SnapshotLoad.CompatWarning}］"
                              : incremental ? "［增量］" : "") +
                          $"{result.RootPath}  逻辑 {SizeFormat.Human(result.TotalLogical)}，" +
                          $"估算占用 {SizeFormat.Human(result.TotalAllocated)}，{SizeFormat.Count(result.TotalFiles)} 文件，" +
                          $"耗时 {result.Elapsed.TotalSeconds:F1}s" +
                          (result.InaccessibleCount > 0 ? $"（{result.InaccessibleCount} 个目录部分不可访问）" : "") +
                          (result.WasCancelled ? "［已取消］" : "");

            // 后台只构建纯数据，回 UI 线程后再填充 ObservableCollection（CollectionView 不允许跨线程改源）
            StatusText = "正在生成空间分析…";
            var reportData = await Task.Run(() => BuildReportData(result, _known!, ct), ct);
            ct.ThrowIfCancellationRequested();
            StatusText = "正在核查清理建议…";
            var suggestions = await Task.Run(() => BuildSuggestionsData(ct), ct);
            ct.ThrowIfCancellationRequested();
            ApplyReportData(reportData);
            ApplySuggestions(suggestions);

            StatusText = result.WasCancelled
                ? "扫描已取消"
                : incremental ? "增量扫描完成" : forceFull ? "全量扫描完成" : "扫描完成";
            ScanDetail = incrementalResult?.Provenance ?? ScanSummary;
            if (incremental)
            {
                await RefreshSnapshotHintAsync(); // 增量已在 TryIncrementalRescan 内落库
                ct.ThrowIfCancellationRequested();
                await RefreshSnapshotsAsync();
            }
            else if (snapshotIssue is not null)
            {
                ShowSnapshotUnavailable(snapshotIssue);
            }
            else
            {
                await SaveSnapshotAsync(result, scanOptions, ledgerRecords, usnCheckpoint, ct);
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            StatusText = "扫描已取消";
        }
        catch (Exception ex)
        {
            var logPath = LogError("扫描失败", ex);
            StatusText = $"扫描失败: {ex.Message}（完整堆栈: {logPath}）";
        }
        finally
        {
            _scanCts = null;
            CancelScanCommand.NotifyCanExecuteChanged();
            IsBusy = false;
        }
    }

    /// <summary>扫描成功后按设置自动保存快照（可牺牲的缓存，失败仅记日志不打断主流程）。</summary>
    private async Task SaveSnapshotAsync(ScanResult result, ScanOptions options, List<FileRecord>? ledgerRecords,
        UsnCheckpoint? usnCheckpoint, CancellationToken ct)
    {
        if (!Services.AppSettings.Current.AutoSnapshot || result.WasCancelled) return;
        try
        {
            StatusText = "正在保存快照…";
            var store = _snapshotStore ??= new SnapshotStore();
            var info = await Task.Run(() => store.Save(result, options, ledgerRecords, SnapshotSavePolicy.Auto, usnCheckpoint, ct), ct);
            ct.ThrowIfCancellationRequested();
            StatusText = info.Deduped
                ? $"扫描完成（已有同内容快照 #{info.SnapshotId}）"
                : $"扫描完成，快照 #{info.SnapshotId} 已保存";
            await RefreshSnapshotHintAsync();
            ct.ThrowIfCancellationRequested();
            await RefreshSnapshotsAsync();
        }
        catch (OperationCanceledException) { throw; }
        catch (SnapshotSchemaException ex)
        {
            ShowSnapshotUnavailable(ex.Message);
        }
        catch (Exception ex)
        {
            var logPath = LogError("快照保存失败", ex);
            StatusText += $"（快照保存失败: {logPath}）";
        }
    }

    private void ShowSnapshotUnavailable(string reason)
    {
        StatusText += "（快照库不可用，本次未保存快照）";
        ScanDetail += $"{Environment.NewLine}{reason}";
    }

    /// <summary>查询当前卷的最新快照，生成状态栏提示与「载入快照」按钮的可见性。</summary>
    private async Task RefreshSnapshotHintAsync()
    {
        try
        {
            var volumeName = SelectedVolume?.Name;
            if (volumeName is null)
            {
                SnapshotHint = "";
                HasSnapshotHint = false;
                return;
            }

            var hint = await Task.Run(() =>
            {
                var store = _snapshotStore ??= new SnapshotStore();
                var id = store.GetLatestSnapshotId(volumeName);
                if (id is null) return null;
                var summary = store.List(volumeName).FirstOrDefault(s => s.SnapshotId == id);
                if (summary is null) return null;
                var age = DateTime.UtcNow - summary.CreatedUtc;
                var ageText = age.TotalMinutes < 1 ? "刚刚"
                    : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} 分钟前"
                    : age.TotalHours < 24 ? $"{age.TotalHours:F0} 小时前"
                    : $"{age.TotalDays:F0} 天前";
                return $"上次扫描: {ageText}（快照 #{id}）";
            });

            SnapshotHint = hint ?? "";
            HasSnapshotHint = hint is not null;
        }
        catch
        {
            // 快照库不可用时静默降级：没有提示也没有按钮
            SnapshotHint = "";
            HasSnapshotHint = false;
        }
    }

    /// <summary>载入当前卷最新快照，走与扫描完成完全相同的渲染链。</summary>
    [RelayCommand]
    private async Task LoadSnapshotAsync()
    {
        if (SelectedVolume is null || IsBusy) return;
        var volumeName = SelectedVolume.Name;
        IsBusy = true;
        try
        {
            var load = await Task.Run(() =>
            {
                var store = _snapshotStore ??= new SnapshotStore();
                var id = store.GetLatestSnapshotId(volumeName);
                return id is null ? null : store.Load(id.Value, volumeName);
            });

            if (load is null)
            {
                StatusText = "该卷还没有快照（扫描成功后会自动保存）";
                return;
            }
            await ApplySnapshotLoadAsync(load, ""); // 状态文案保持「已载入快照」，验收脚本按这个字符串断言
        }
        catch (Exception ex)
        {
            var logPath = LogError("载入快照失败", ex);
            StatusText = $"载入快照失败: {ex.Message}（完整堆栈: {logPath}）";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 快照载入后的统一渲染链（扫描完成、载入最新、载入选中三条路径共用）。
    /// suffix 追加在「已载入快照」后面：载入最新传空，按 id 载入传「 #39」。
    /// </summary>
    private async Task ApplySnapshotLoadAsync(SnapshotLoad load, string suffix)
    {
        if (load.Result is null)
        {
            StatusText = "快照不可用: " + string.Join("; ", load.InvalidReasons);
            return;
        }

        var result = load.Result;
        _known ??= KnownPaths.Resolve();
        ScanSummary = $"［快照］{result.RootPath}  逻辑 {SizeFormat.Human(result.TotalLogical)}，" +
                      $"估算占用 {SizeFormat.Human(result.TotalAllocated)}，{SizeFormat.Count(result.TotalFiles)} 文件" +
                      (load.CoverageWarning is { } warning ? $"［{warning}］" : "");
        ScanDetail = string.Join("；", load.StaleReasons.Prepend(ScanSummary));

        // 与扫描完成完全相同的渲染链
        var reportData = await Task.Run(() => BuildReportData(result, _known!));
        ApplyReportData(reportData);
        var suggestions = await Task.Run(() => BuildSuggestionsData());
        ApplySuggestions(suggestions);

        StatusText = $"已载入快照{suffix}" +
            (load.StaleReasons.Count > 0 ? "（可能过时: " + string.Join("; ", load.StaleReasons) + "）" : "");
        SnapshotHint = "";
        HasSnapshotHint = false;
    }

    // ---------- 快照管理页（v1.1） ----------

    /// <summary>读全库快照列表（一次查询，后台线程）。</summary>
    [RelayCommand]
    private async Task RefreshSnapshotsAsync()
    {
        try
        {
            var rows = await Task.Run(() =>
            {
                var store = _snapshotStore ??= new SnapshotStore();
                return store.List().Select(s => new SnapshotRowVM(
                    s.SnapshotId, s.CreatedUtc, s.Kind, s.RootPath, s.ChainDepth, s.BaseSnapshotId,
                    s.TotalAllocated, s.FileCount, s.DirCount, s.ScannerVersion, s.Scope)).ToList();
            });

            var keepId = SelectedSnapshot?.Id;
            Snapshots.Clear();
            foreach (var r in rows) Snapshots.Add(r);

            SnapshotPageSummary = rows.Count == 0
                ? "还没有快照（扫描成功后会自动保存一份）"
                : $"共 {rows.Count} 份，每卷自动保留最近 {SnapshotStore.DefaultKeep} 份";
            SelectedSnapshot = rows.FirstOrDefault(r => r.Id == keepId) ?? rows.FirstOrDefault();
        }
        catch (Exception ex)
        {
            SnapshotPageSummary = "读快照库失败";
            StatusText = $"读取快照列表失败: {ex.Message}";
        }
    }

    /// <summary>载入列表里选中的那一份（可跨卷；载入后把当前卷切到该快照所属卷）。</summary>
    [RelayCommand]
    private async Task LoadSelectedSnapshotAsync()
    {
        if (SelectedSnapshot is not { } row) { StatusText = "请先在列表里选中一份快照"; return; }
        if (row.Scope is null) { StatusText = $"快照 #{row.Id} 的扫描范围未核验，请重新扫描"; return; }
        if (IsBusy) return;

        IsBusy = true;
        try
        {
            var load = await Task.Run(() => (_snapshotStore ??= new SnapshotStore()).Load(row.Id, row.RootPath));

            var volume = Volumes.FirstOrDefault(v => row.Scope.MatchesPath(v.Name));
            if (volume is not null && !ReferenceEquals(volume, SelectedVolume))
                SelectedVolume = volume; // 让后续扫描/提示/面包屑都跟着这份快照的卷走

            await ApplySnapshotLoadAsync(load, $" #{row.Id}");
        }
        catch (Exception ex)
        {
            var logPath = LogError("载入选中快照失败", ex);
            StatusText = $"载入快照失败: {ex.Message}（完整堆栈: {logPath}）";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>删除列表里选中的那一份（默认按钮是「否」，Esc 等同取消）。</summary>
    [RelayCommand]
    private async Task DeleteSelectedSnapshotAsync()
    {
        if (SelectedSnapshot is not { } row) { StatusText = "请先在列表里选中一份快照"; return; }

        var dependents = Snapshots.Count(s => s.BaseSnapshotId == row.Id);
        var answer = System.Windows.MessageBox.Show(
            $"确定删除快照 #{row.Id} 吗？\n\n{row.RootPath}  {row.CreatedText}  {row.KindText}  {row.SizeText}\n\n" +
            (dependents > 0 ? $"注意：有 {dependents} 份增量以它为基底；删除后这些快照仍可载入，但链深/溯源信息会断。\n\n" : "") +
            "删除后这份缓存不可恢复，要再要只能重新扫描。",
            "删除快照", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No);
        if (answer != System.Windows.MessageBoxResult.Yes)
        {
            StatusText = "已取消删除";
            return;
        }

        try
        {
            var ok = await Task.Run(() => (_snapshotStore ??= new SnapshotStore()).Delete(row.Id));
            StatusText = ok ? $"已删除快照 #{row.Id}" : $"快照 #{row.Id} 已不存在";
            await RefreshSnapshotsAsync();
            await RefreshSnapshotHintAsync();
        }
        catch (Exception ex)
        {
            var logPath = LogError("删除快照失败", ex);
            StatusText = $"删除快照失败: {ex.Message}（完整堆栈: {logPath}）";
        }
    }

    /// <summary>按每卷保留 N 份清理旧快照（与 CLI 的 prune 同一条策略）。</summary>
    [RelayCommand]
    private async Task PruneSnapshotsAsync()
    {
        var answer = System.Windows.MessageBox.Show(
            $"按每卷保留最近 {SnapshotStore.DefaultKeep} 份来清理旧快照吗？\n\n超出份数的快照会被永久删除（不可恢复）。",
            "清理旧快照", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.No);
        if (answer != System.Windows.MessageBoxResult.Yes)
        {
            StatusText = "已取消清理";
            return;
        }

        try
        {
            var removed = await Task.Run(() => (_snapshotStore ??= new SnapshotStore()).PruneAll(SnapshotStore.DefaultKeep));
            var total = removed.Sum(r => r.PrunedIds.Count);
            StatusText = total == 0 ? "没有需要清理的快照" : $"已清理 {total} 份旧快照";
            await RefreshSnapshotsAsync();
            await RefreshSnapshotHintAsync();
        }
        catch (Exception ex)
        {
            var logPath = LogError("清理快照失败", ex);
            StatusText = $"清理快照失败: {ex.Message}（完整堆栈: {logPath}）";
        }
    }

    /// <summary>GUI 错误日志：写入完整异常堆栈，便于定位。</summary>
    private static string LogError(string title, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DiskSense");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "gui-error.log");
            File.AppendAllText(logPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {title}\r\n{ex}\r\n\r\n");
            return logPath;
        }
        catch
        {
            return "<无法写入日志>";
        }
    }

    private sealed record ReportData(
        List<CategoryRow> Rows,
        List<TextRow> Dirs,
        List<TextRow> Files,
        List<AppUsage> Apps,
        DirNodeVM RootVM,
        DirNode Root,
        IReadOnlyList<TreemapCell> TreemapCells,
        IReadOnlyDictionary<string, DirNode> TreemapChildren);

    private static ReportData BuildReportData(ScanResult result, KnownPaths known, CancellationToken ct = default)
    {
        var report = ClassificationReport.Build(result, known, ct: ct);
        long total = Math.Max(result.TotalAllocated, 1);

        var rows = new List<CategoryRow>();
        foreach (var cat in new[] { FileCategory.System, FileCategory.AppData, FileCategory.Personal, FileCategory.DevCache, FileCategory.Other })
        {
            if (!report.Categories.TryGetValue(cat, out var s) || s.AllocatedSize == 0) continue;
            rows.Add(new CategoryRow(
                FileCategoryText.Of(cat),
                SizeFormat.Human(s.AllocatedSize),
                SizeFormat.Percent(s.AllocatedSize, total),
                Math.Clamp(320.0 * s.AllocatedSize / total, 0, 320)));
        }

        ct.ThrowIfCancellationRequested();
        var frame = BuildTreemapFrame(result.Root, known);
        return new ReportData(
            rows,
            report.PersonalTopDirs.Take(15).Select(x => new TextRow(x.Label, SizeFormat.Human(x.Bytes))).ToList(),
            report.PersonalTopFiles.Take(15).Select(x => new TextRow(x.Path, SizeFormat.Human(x.Bytes))).ToList(),
            report.Apps.Where(a => a.Bytes > 0).Take(20).ToList(),
            new DirNodeVM(result.Root),
            result.Root,
            frame.Cells,
            frame.Children);
    }

    private sealed record TreemapFrame(
        IReadOnlyList<TreemapCell> Cells,
        IReadOnlyDictionary<string, DirNode> Children);

    /// <summary>色块与下钻索引一起在后台构建，UI 线程只接最终列表（大目录不卡界面）。</summary>
    private static TreemapFrame BuildTreemapFrame(DirNode focus, KnownPaths? known)
    {
        var cells = TreemapModel.Build(focus, known);
        var children = new Dictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in focus.Children)
            if (!c.IsReparsePoint && c.AllocatedSize > 0) children[c.Path] = c;
        return new TreemapFrame(cells, children);
    }

    private void ApplyReportData(ReportData data)
    {
        CategoryRows.Clear();
        foreach (var r in data.Rows) CategoryRows.Add(r);
        PersonalDirs.Clear();
        foreach (var d in data.Dirs) PersonalDirs.Add(d);
        PersonalFiles.Clear();
        foreach (var f in data.Files) PersonalFiles.Add(f);
        Apps.Clear();
        foreach (var a in data.Apps) Apps.Add(a);
        TreeRoots.Clear();
        TreeRoots.Add(data.RootVM);

        _treemapRoot = data.Root;
        _treemapNavVersion++;
        IsTreemapBusy = false;
        SetTreemapFocus(data.Root, data.TreemapCells, data.TreemapChildren);
    }

    /// <summary>切换空间地图焦点：只提交后台算好的色块与下钻索引（UI 线程不遍历子目录）。</summary>
    private void SetTreemapFocus(DirNode focus, IReadOnlyList<TreemapCell> cells,
        IReadOnlyDictionary<string, DirNode> children)
    {
        _treemapFocus = focus;
        OnPropertyChanged(nameof(TreemapFocus));
        _treemapChildren = children;

        TreemapCells = cells;
        TreemapPathText = BreadcrumbOf(focus);

        var shown = cells.Count(c => !c.IsAggregate);
        var folded = cells.FirstOrDefault(c => c.IsAggregate);
        TreemapSummary = $"{shown} 个目录 · 合计 {SizeFormat.Human(focus.AllocatedSize)}" +
                         (folded is null ? "" : $"（{folded.MergedCount} 个小目录折叠为「其他」）") +
                         (cells.Count == 0 ? " · 该层没有可显示的目录" : " · 单击色块下钻");
        CanTreemapUp = focus.Parent is not null;
    }

    public DirNode? TreemapFocus => _treemapFocus;

    private static string BreadcrumbOf(DirNode node)
    {
        var names = new List<string>();
        for (var n = node; n is not null; n = n.Parent)
            names.Add(string.IsNullOrEmpty(n.Name) ? n.Path : n.Name);
        names.Reverse();
        return string.Join(" › ", names);
    }

    /// <summary>色块被点击：还有子目录就下钻一层（布局在后台算，UI 只接最终列表）。</summary>
    public async Task ActivateTreemapCellAsync(TreemapCell cell)
    {
        if (IsTreemapBusy || !cell.CanDrill) return;
        if (_treemapChildren.TryGetValue(cell.Path, out var child))
            await NavigateTreemapAsync(child);
    }

    [RelayCommand]
    private async Task TreemapUpAsync()
    {
        if (IsTreemapBusy || _treemapFocus?.Parent is not { } parent) return;
        await NavigateTreemapAsync(parent);
    }

    [RelayCommand]
    private async Task TreemapResetAsync()
    {
        if (IsTreemapBusy || _treemapRoot is null) return;
        await NavigateTreemapAsync(_treemapRoot);
    }

    /// <summary>
    /// 切换空间地图焦点。TreemapModel 的排序/长尾折叠/下钻索引都在后台线程完成，
    /// 期间状态条显示“布局计算中”，完成后一次性提交色块列表。
    /// </summary>
    private async Task NavigateTreemapAsync(DirNode focus)
    {
        var version = ++_treemapNavVersion;
        var previousStatus = StatusText;
        IsTreemapBusy = true;
        TreemapSummary = "布局计算中…";
        StatusText = "空间地图布局计算中…";
        try
        {
            var frame = await Task.Run(() => BuildTreemapFrame(focus, _known));
            if (version != _treemapNavVersion)
            {
                // 扫描/载入快照已接管状态栏，只把自己写的临时文案收回
                if (StatusText == "空间地图布局计算中…") StatusText = previousStatus;
                return;
            }
            SetTreemapFocus(focus, frame.Cells, frame.Children);
            StatusText = previousStatus;
        }
        catch (Exception ex)
        {
            if (version == _treemapNavVersion)
            {
                TreemapSummary = "布局计算失败";
                StatusText = $"空间地图布局失败: {ex.Message}";
            }
        }
        finally
        {
            if (version == _treemapNavVersion) IsTreemapBusy = false;
        }
    }

    private List<SuggestionVM> BuildSuggestionsData(CancellationToken ct = default)
    {
        var rulesDir = Path.Combine(AppContext.BaseDirectory, "rules");
        var rules = RuleEngine.LoadFromDirectory(rulesDir);
        var evals = RuleEngine.EvaluateAll(rules.Where(r => r.Risk != RiskLevel.Advanced), ct);

        var list = new List<SuggestionVM>();
        foreach (var ev in evals.OrderByDescending(e => e.TotalBytes))
        {
            ct.ThrowIfCancellationRequested();
            var svm = new SuggestionVM { Evaluation = ev };
            svm.IsChosen = svm.Executable && ev.Rule.CanIncludeInSafeBatch;
            if (ev.Rule.PerFile)
            {
                foreach (var mf in ev.MatchedFiles.OrderByDescending(f => f.Bytes).Take(500))
                    svm.Files.Add(new InstallerFileVM
                        { FullPath = mf.Path, Bytes = mf.Bytes, ModifiedUtc = mf.ModifiedUtc });
            }
            list.Add(svm);
        }
        return list;
    }

    private void ApplySuggestions(List<SuggestionVM> items)
    {
        Suggestions.Clear();
        foreach (var svm in items)
        {
            svm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SuggestionVM.IsChosen))
                    UpdateCleanSummary();
            };
            foreach (var f in svm.Files)
                f.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(InstallerFileVM.IsChosen))
                        UpdateCleanSummary();
                };
            Suggestions.Add(svm);
        }
        UpdateCleanSummary();
    }

    [RelayCommand]
    private void ToggleSafe()
    {
        foreach (var suggestion in Suggestions)
        {
            suggestion.IsChosen = suggestion.Executable && suggestion.Rule.CanIncludeInSafeBatch;
            foreach (var file in suggestion.Files) file.IsChosen = false;
        }
        UpdateCleanSummary();
    }

    /// <summary>PerFile 规则以「是否有勾选文件」为选中态，其余规则看 IsChosen。</summary>
    private static bool IsRuleSelected(SuggestionVM s)
        => s.Rule.PerFile ? s.Files.Any(f => f.IsChosen) : s.IsChosen;

    private static long SelectedBytes(SuggestionVM s)
        => s.Rule.PerFile ? s.Files.Where(f => f.IsChosen).Sum(f => f.Bytes) : s.Evaluation.TotalBytes;

    private static string DescribeSelectedBytes(IReadOnlyList<SuggestionVM> chosen)
    {
        var bytes = SizeFormat.Human(chosen.Sum(SelectedBytes));
        var pending = chosen.Count(s => s.Evaluation.EstimateRequiresElevation);
        return pending == 0 ? $"预计处理 {bytes}"
            : $"预计处理已知部分 {bytes}，{pending} 项体积未完全估算";
    }

    [RelayCommand]
    private void UpdateCleanSummary()
    {
        var chosen = Suggestions.Where(IsRuleSelected).ToList();
        CleanSummary = chosen.Count == 0
            ? "尚未勾选任何清理项"
            : $"已选 {chosen.Count} 项，{DescribeSelectedBytes(chosen)}";
    }

    [RelayCommand]
    private async Task CleanSelectedAsync()
    {
        if (IsBusy) return;
        var chosen = Suggestions.Where(s => s.Executable && IsRuleSelected(s))
            .OrderByDescending(s => s.Rule.Kind == RuleAction.Permanent)
            .ThenByDescending(s => s.Rule.Risk)
            .ToList();
        if (chosen.Count == 0)
        {
            StatusText = "请先勾选要清理的项目";
            return;
        }

        var filesAndCommands = chosen.Where(s => s.Rule.Kind != RuleAction.EmptyRecycleBin).ToList();
        var emptyRecycleBin = chosen.Where(s => s.Rule.Kind == RuleAction.EmptyRecycleBin).ToList();
        var confirmed = new List<(SuggestionVM Suggestion, IReadOnlySet<string>? Paths)>();
        if (filesAndCommands.Count > 0)
        {
            var preview = filesAndCommands.Select(s => new CleanupPreviewRequest(s, s.Rule.PerFile
                ? s.ChosenFiles.Select(f => f.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null)).ToArray();
            var dialog = new CleanupConfirmationWindow(preview,
                $"已选 {filesAndCommands.Count} 项，{DescribeSelectedBytes(filesAndCommands)}", emptyRecycleBin.Count > 0)
            {
                Owner = System.Windows.Application.Current.MainWindow,
            };
            if (dialog.ShowDialog() != true) return;
            confirmed.AddRange(dialog.Rows.Where(r => r.CanExecute).Select(r => (r.Suggestion, r.OnlyPaths)));
        }
        if (emptyRecycleBin.Count > 0 && ConfirmEmptyRecycleBin(confirmed.Count > 0))
            confirmed.InsertRange(0, emptyRecycleBin.Select(s => (s, (IReadOnlySet<string>?)null)));
        if (confirmed.Count == 0) return;

        IsBusy = true;
        using var cleanup = new CancellationTokenSource();
        _cleanupCts = cleanup;
        var ct = cleanup.Token;
        CancelScanCommand.NotifyCanExecuteChanged();
        _failedGroups.Clear();
        HasCleanupFailures = false;
        HasAnyCleanupFailure = false;
        CleanupFailures.Clear();
        CleanupFailureHeader = "";
        CleanupFailureExportHint = "";
        int ok = 0, fail = 0;
        var totals = new CleanupTotals();
        string spaceChange = "";
        var logs = new List<string>();
        var auditErrors = new List<string>();
        var failures = new List<CleanupItemResult>(); // 失败明细，用来在结果里说清原因
        bool recycleBinIncomplete = false;
        string completion = "清理完成";
        try
        {
            var freeBefore = await Task.Run(VolumeFreeSpace.Capture);
            foreach (var (s, onlyPaths) in confirmed)
            {
                if (ct.IsCancellationRequested) break;
                var emptyingBin = s.Rule.Kind == RuleAction.EmptyRecycleBin;
                StatusText = emptyingBin ? "正在检查 Windows 回收站…" : $"正在清理: {s.Title}…";
                IProgress<string> binProgress = new Progress<string>(message =>
                {
                    if (ReferenceEquals(_cleanupCts, cleanup) && !ct.IsCancellationRequested &&
                        StatusText == "正在检查 Windows 回收站…")
                        StatusText = message;
                });
                try
                {
                    // 普通规则执行完并写入审计后再停止。清空回收站的独立进程可立即终止。
                    var report = await Task.Run(() =>
                        CleanupService.ExecuteRule(s.Rule, forcePermanent: false,
                            emptyingBin ? ct : CancellationToken.None, emptyingBin ? binProgress.Report : null,
                            onlyPaths: onlyPaths));
                    ok += report.OkCount;
                    fail += report.FailCount;
                    totals.Add(s.Rule.Kind, report);
                    failures.AddRange(report.Items.Where(i => !i.Ok));
                    RememberRetryable(s.Rule, report.Items);
                    if (!string.IsNullOrEmpty(report.LogFile)) logs.Add(report.LogFile);
                    if (!string.IsNullOrEmpty(report.LogError)) auditErrors.Add(report.LogError);
                    recycleBinIncomplete = emptyingBin && !report.OverallOk;
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) break;
                    StatusText = $"已跳过（{s.Title}）";
                }
                catch (Exception ex)
                {
                    fail++;
                    failures.Add(new CleanupItemResult
                    {
                        Path = s.Title,
                        Ok = false,
                        Error = ex.Message,
                        FailureKind = emptyingBin ? CleanupFailureKind.RecycleBinIncomplete : CleanupFailureKind.Other,
                    });
                    StatusText = $"{s.Title} 失败: {ex.Message}";
                    recycleBinIncomplete = emptyingBin;
                }
                if (recycleBinIncomplete) break;
            }
            spaceChange = VolumeFreeSpace.DescribeChange(freeBefore, await Task.Run(VolumeFreeSpace.Capture));
            completion = ct.IsCancellationRequested ? "清理已停止" :
                recycleBinIncomplete ? "清空回收站未完成，已停止本次清理" : "清理完成";
            StatusText = completion;
            if (!ct.IsCancellationRequested && !recycleBinIncomplete)
                await RefreshSuggestionsAfterCleanupAsync();
        }
        finally
        {
            _cleanupCts = null;
            CancelScanCommand.NotifyCanExecuteChanged();
            UpdateRetryState(failures);
            ShowFailures(failures);
            IsBusy = false;
        }

        ShowCleanupResult(completion, ok, fail, totals, spaceChange, failures, logs, auditErrors);
    }

    private static bool ConfirmEmptyRecycleBin(bool alongsideOtherRules)
        => System.Windows.MessageBox.Show(
            "将永久清空各卷回收站，包括先前留下的待恢复文件。清空后无法还原。" +
            (alongsideOtherRules ? "\n先清空回收站，然后再处理本次勾选的其他规则。" : "") +
            "\n\n是否清空回收站？",
            "单独确认清空回收站", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;

    private async Task RefreshSuggestionsAfterCleanupAsync()
    {
        try
        {
            ApplySuggestions(await Task.Run(() => BuildSuggestionsData()));
        }
        catch (Exception ex)
        {
            StatusText = $"执行已结束，刷新清理建议失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 重试上一次没删掉的项：只处理当时失败的路径（不含"已不存在"），
    /// 用来覆盖"当时有程序占着，现在退出了"和"补了管理员权限"两种情况。
    /// </summary>
    [RelayCommand]
    private async Task RetryFailedCleanupAsync()
    {
        if (IsBusy || !HasCleanupFailures) return;
        var groups = _failedGroups.ToList();
        _failedGroups.Clear();
        HasCleanupFailures = false;
        HasAnyCleanupFailure = false;
        CleanupFailures.Clear();
        CleanupFailureHeader = "";
        CleanupFailureExportHint = "";

        IsBusy = true;
        int ok = 0, fail = 0;
        var totals = new CleanupTotals();
        string spaceChange = "";
        var logs = new List<string>();
        var auditErrors = new List<string>();
        var failures = new List<CleanupItemResult>();
        try
        {
            var freeBefore = await Task.Run(VolumeFreeSpace.Capture);
            foreach (var g in groups)
            {
                StatusText = $"正在重试: {g.Rule.Title}…";
                try
                {
                    var report = await Task.Run(() =>
                        CleanupService.ExecuteRule(g.Rule, forcePermanent: false, CancellationToken.None,
                            onlyPaths: g.Paths));
                    ok += report.OkCount;
                    fail += report.FailCount;
                    totals.Add(g.Rule.Kind, report);
                    failures.AddRange(report.Items.Where(i => !i.Ok));
                    RememberRetryable(g.Rule, report.Items);
                    if (!string.IsNullOrEmpty(report.LogFile)) logs.Add(report.LogFile);
                    if (!string.IsNullOrEmpty(report.LogError)) auditErrors.Add(report.LogError);
                }
                catch (Exception ex)
                {
                    fail += g.Paths.Count;
                    failures.AddRange(g.Paths.Select(path => new CleanupItemResult
                    {
                        Path = path,
                        Error = ex.Message,
                        FailureKind = CleanupFailureKind.Other,
                    }));
                    _failedGroups.Add(g);
                    StatusText = $"{g.Rule.Title} 重试失败: {ex.Message}";
                }
            }
            spaceChange = VolumeFreeSpace.DescribeChange(freeBefore, await Task.Run(VolumeFreeSpace.Capture));
            StatusText = "重试完成";
            await RefreshSuggestionsAfterCleanupAsync();
        }
        finally
        {
            UpdateRetryState(failures);
            ShowFailures(failures);
            IsBusy = false;
        }

        ShowCleanupResult("重试完成", ok, fail, totals, spaceChange, failures, logs, auditErrors);
    }

    /// <summary>
    /// 把失败明细铺到清理页底部：逐条给路径、原因、大小；"已不存在"的也列出来但不建议重试。
    /// 面板是否显示由 HasCleanupFailures 决定（没有可重试项就不占地方）。
    /// </summary>
    private void ShowFailures(IReadOnlyList<CleanupItemResult> failures)
    {
        _lastFailures = failures.ToList();
        CleanupFailures.Clear();
        foreach (var f in failures)
        {
            CleanupFailures.Add(new CleanupFailureRowVM(
                f.Path,
                Shorten(f.Path),
                f.FailureKind == CleanupFailureKind.RecycleBinIncomplete && f.Error is not null
                    ? f.Error
                    : CleanupFailure.Describe(f.FailureKind),
                f.Bytes > 0 ? SizeFormat.Human(f.Bytes) : "—",
                CanRetryFailure(f)));
        }

        var retryable = failures.Count(CanRetryFailure);
        HasAnyCleanupFailure = failures.Count > 0;
        if (failures.Count == 0) CleanupFailureExportHint = "";
        CleanupFailureHeader = failures.Count == 0
            ? ""
            : $"上次未删除 {failures.Count} 项（可重试 {retryable} 项）";
    }

    /// <summary>
    /// 只重试这一条失败项：成功后从明细里移除，仍失败则就地更新原因（不弹完成框，方便逐条试）。
    /// 规则从待重试分组里按路径反查——行里只放路径，避免把规则身份也搬进 UI。
    /// </summary>
    [RelayCommand]
    private async Task RetryFailureRow(string? path)
    {
        if (IsBusy || string.IsNullOrEmpty(path)) return;
        var group = _failedGroups.FirstOrDefault(g => g.Paths.Contains(path));
        if (group is null)
        {
            StatusText = "这一项不在待重试清单里（可能已不存在），请重新清理";
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = $"正在重试: {Shorten(path)}…";
            var only = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
            var (report, spaceChange) = await Task.Run(() =>
            {
                var before = VolumeFreeSpace.Capture();
                var result = CleanupService.ExecuteRule(group.Rule, forcePermanent: false,
                    CancellationToken.None, onlyPaths: only);
                return (result, VolumeFreeSpace.DescribeChange(before, VolumeFreeSpace.Capture()));
            });
            var totals = new CleanupTotals();
            totals.Add(group.Rule.Kind, report);
            CleanSummary = $"{totals.Describe()}，{spaceChange}";
            var item = report.Items.FirstOrDefault(
                i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));

            if (item is null)
            {
                StatusText = "此路径未处理，可能已移走或规则已变化。";
            }
            else if (item.Ok)
            {
                RemoveFailedPath(path);
                var idx = _lastFailures.FindIndex(
                    f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) _lastFailures.RemoveAt(idx);
                StatusText = $"{(group.Rule.Kind == RuleAction.Recycle ? "已移入回收站" : "已永久删除")}: {Shorten(path)}";
            }
            else
            {
                var idx = _lastFailures.FindIndex(
                    f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) _lastFailures[idx] = item; else _lastFailures.Add(item);
                StatusText = $"仍然失败: {CleanupFailure.Describe(item.FailureKind)}";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"重试失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            UpdateRetryState(_lastFailures);
            ShowFailures(_lastFailures);
        }
    }

    /// <summary>从待重试分组里移除一条路径，并在该组清空时删掉它。</summary>
    private void RemoveFailedPath(string path)
    {
        for (var i = _failedGroups.Count - 1; i >= 0; i--)
        {
            var g = _failedGroups[i];
            g.Paths.Remove(path);
            if (g.Paths.Count == 0) _failedGroups.RemoveAt(i);
        }
    }

    /// <summary>复制单条失败路径，便于去定位占用它的程序。</summary>
    [RelayCommand]
    private void CopyFailurePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        CopyToClipboard(path, "已复制 1 条失败路径");
    }

    /// <summary>一次复制全部失败路径（换行分隔），方便贴进别处排查或脚本处理。</summary>
    [RelayCommand]
    private void CopyAllFailurePaths()
    {
        if (CleanupFailures.Count == 0) return;
        CopyToClipboard(string.Join(Environment.NewLine, CleanupFailures.Select(f => f.Path)),
            $"已复制 {CleanupFailures.Count} 条失败路径");
    }

    /// <summary>
    /// 导出失败明细 CSV（UTF-8 BOM，Excel 直接打开不乱码）。默认写到审计目录，
    /// 文件名带毫秒时间戳，不覆盖旧导出；路径回显在面板里。
    /// </summary>
    [RelayCommand]
    private void ExportFailuresCsv()
    {
        if (_lastFailures.Count == 0) return;
        try
        {
            var name = $"cleanup-failures_{DateTime.Now:yyyyMMdd_HHmmss_fff}.csv";
            var path = Path.Combine(AuditLog.AuditDir, name);
            CleanupFailureCsv.Write(path, _lastFailures);
            CleanupFailureExportHint = $"已导出 {_lastFailures.Count} 条: {path}";
            StatusText = $"已导出 {_lastFailures.Count} 条失败明细";
        }
        catch (Exception ex)
        {
            CleanupFailureExportHint = "";
            StatusText = $"导出失败明细失败: {ex.Message}";
        }
    }

    private void CopyToClipboard(string text, string okMessage)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            StatusText = okMessage;
        }
        catch (Exception ex)
        {
            StatusText = $"复制失败（剪贴板被占用？）: {ex.Message}";
        }
    }

    /// <summary>把"还可能重试成功"的失败项（排除已不存在）记进待重试分组。</summary>
    private void RememberRetryable(CleanupRule rule, IEnumerable<CleanupItemResult> items)
    {
        if (rule.RequiresAdmin || rule.Kind is not (RuleAction.Recycle or RuleAction.Permanent)) return;
        var paths = items.Where(i => !i.Ok && i.FailureKind != CleanupFailureKind.NotFound &&
                                    Path.IsPathFullyQualified(i.Path))
            .Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (paths.Count > 0) _failedGroups.Add(new FailedRetryGroup(rule, paths));
    }

    private bool CanRetryFailure(CleanupItemResult item)
        => item.FailureKind != CleanupFailureKind.NotFound && _failedGroups.Any(group => group.Paths.Contains(item.Path));

    private void UpdateRetryState(IEnumerable<CleanupItemResult> failures)
    {
        var retryable = failures.Count(CanRetryFailure);
        HasCleanupFailures = retryable > 0;
        RetryFailuresText = retryable > 0 ? $"重试失败项（{retryable}）" : "重试失败项";
    }

    private void ShowCleanupResult(string title, int ok, int fail, CleanupTotals totals, string spaceChange,
        IReadOnlyList<CleanupItemResult> failures, IReadOnlyList<string> logs, IReadOnlyList<string> auditErrors)
    {
        var hint = CleanupFailure.TopHint(failures);
        var failDetail = fail == 0
            ? ""
            : $"\n失败原因：{CleanupFailure.Summary(failures)}\n" +
              (hint is not null ? $"建议：{hint}\n" : "") +
              (failures.Count > 0
                  ? $"\n前 {Math.Min(failures.Count, 5)} 个失败项：\n" +
                    string.Join("\n", failures.Take(5).Select(f => $"  • {Shorten(f.Path)} — {f.Error}")) +
                    (failures.Count > 5 ? $"\n（其余 {failures.Count - 5} 项见清理页底部的失败明细）" : "") + "\n"
                  : "");

        var canCopySummary = fail > 0;
        CleanSummary = $"{title}，成功 {ok} 项，失败 {fail} 项，{totals.Describe()}";
        var message = $"{title}。\n\n成功 {ok} 项，失败 {fail} 项。\n{totals.Describe()}。\n{spaceChange}。\n" +
                      failDetail +
                      (logs.Count > 0 ? $"\n审计日志:\n{string.Join("\n", logs.Take(3))}" : auditErrors.Count > 0
                          ? "\n⚠ " + string.Join("\n", auditErrors.Take(3)) + "\n本次清理未留下完整审计记录！"
                          : "") +
                      (canCopySummary ? "\n是否将失败原因汇总复制到剪贴板？" : "");
        var result = System.Windows.MessageBox.Show(
            message, "DiskSense",
            canCopySummary ? System.Windows.MessageBoxButton.YesNo : System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Information);

        if (canCopySummary && result == System.Windows.MessageBoxResult.Yes)
        {
            try
            {
                System.Windows.Clipboard.SetText(BuildFailureClipboardSummary(title, fail, failures));
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"复制失败原因汇总失败（剪贴板被占用？）: {ex.Message}",
                    "DiskSense", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
        }
    }

    /// <summary>完成框里可复制的失败原因汇总：标题、时间、总数，再按原因分组逐行计数。</summary>
    private static string BuildFailureClipboardSummary(string title, int fail,
        IReadOnlyList<CleanupItemResult> failures)
    {
        var lines = new List<string>
        {
            $"DiskSense {title} — 失败原因汇总",
            $"时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"失败: {fail} 项",
        };
        foreach (var part in (CleanupFailure.Summary(failures) ?? "").Split(" / ",
                     StringSplitOptions.RemoveEmptyEntries))
            lines.Add($"- {part}");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>对话框里缩短过长路径：保留开头盘符与末尾文件名，中间省略。</summary>
    private static string Shorten(string path) =>
        path.Length <= 72 ? path : path[..30] + "…" + path[^40..];
}
