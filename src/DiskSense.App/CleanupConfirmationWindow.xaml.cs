using System.Windows;
using DiskSense.App.ViewModels;
using DiskSense.Core.Cleanup;
using DiskSense.Core.Rules;

namespace DiskSense.App;

internal sealed record CleanupPreviewRequest(SuggestionVM Suggestion, IReadOnlySet<string>? SelectedPaths);
internal sealed record CleanupPathRow(string Kind, string Path);
internal sealed record CleanupConfirmationRow(
    SuggestionVM Suggestion,
    IReadOnlySet<string>? OnlyPaths,
    bool CanExecute,
    string PathSummary,
    string Notice,
    IReadOnlyList<CleanupPathRow> Paths)
{
    public string Title => Suggestion.Title;
    public bool IsPermanent => Suggestion.Rule.Kind == RuleAction.Permanent;
    public string Method => (Suggestion.Rule.Kind == RuleAction.Recycle ? "移入回收站" : Suggestion.MethodText)
        + (Suggestion.Rule.RequiresAdmin ? " · 需管理员" : "");
    public bool HasPaths => Paths.Count > 0;
    public bool HasNotice => Notice.Length > 0;
}

public partial class CleanupConfirmationWindow : Window
{
    private readonly IReadOnlyList<CleanupPreviewRequest> _requests;
    private readonly bool _alsoEmptyRecycleBin;

    internal IReadOnlyList<CleanupConfirmationRow> Rows { get; private set; } = [];

    internal CleanupConfirmationWindow(IReadOnlyList<CleanupPreviewRequest> requests, string summary,
        bool alsoEmptyRecycleBin)
    {
        InitializeComponent();
        _requests = requests;
        _alsoEmptyRecycleBin = alsoEmptyRecycleBin;
        Summary.Text = summary;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        CancelButton.Focus();
        using var cancellation = new CancellationTokenSource();
        EventHandler onClose = (_, _) => cancellation.Cancel();
        Closed += onClose;
        try
        {
            Rows = await Task.Run(() => _requests.Select(r => BuildRow(r, cancellation.Token)).ToArray(),
                cancellation.Token);
            if (cancellation.IsCancellationRequested)
                return;

            RuleList.ItemsSource = Rows;
            var hasWork = Rows.Any(r => r.CanExecute);
            PreviewStatus.Text = hasWork ? "" : "当前没有可执行的清理项";
            PreviewStatus.Visibility = hasWork ? Visibility.Collapsed : Visibility.Visible;
            ConfirmButton.Content = !hasWork && _alsoEmptyRecycleBin ? "继续" : "确认清理";
            ConfirmButton.IsEnabled = hasWork || _alsoEmptyRecycleBin;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!cancellation.IsCancellationRequested)
                PreviewStatus.Text = $"无法读取清理路径：{ex.Message}";
        }
        finally
        {
            Closed -= onClose;
        }
    }

    private static CleanupConfirmationRow BuildRow(CleanupPreviewRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var suggestion = request.Suggestion;
        var rule = suggestion.Rule;
        if (rule.Kind == RuleAction.Command)
            return new CleanupConfirmationRow(suggestion, null, true, "官方命令", "由系统命令决定处理范围。",
                string.IsNullOrWhiteSpace(rule.Command) ? [] : [new("命令", rule.Command)]);

        var preview = CleanupExecutor.Preview(rule, request.SelectedPaths, ct);
        var paths = new List<CleanupPathRow>();
        var notes = new List<string>();
        if (rule.RequiresAdmin && rule.PerFile)
        {
            notes.Add("管理员规则暂不支持逐文件执行。");
        }
        else if (rule.RequiresAdmin)
        {
            notes.Add("授权后按规则范围重新枚举，可能发现更多路径。");
            foreach (var target in rule.Targets)
            {
                var kind = target.Mode?.ToLowerInvariant() switch
                {
                    "file" => "文件范围",
                    "whole" => "整目录范围",
                    "files" => "匹配文件范围",
                    _ => "目录内容范围",
                };
                var path = Environment.ExpandEnvironmentVariables(target.Path);
                if (preview.UnreadableTargets.Contains(path, StringComparer.OrdinalIgnoreCase))
                    kind = "需授权读取";
                paths.Add(new CleanupPathRow(kind, path));
            }
            foreach (var root in preview.UnreadableTargets)
                if (!paths.Any(p => p.Path.Equals(root, StringComparison.OrdinalIgnoreCase)))
                    paths.Add(new CleanupPathRow("需授权读取", root));
        }
        else
        {
            foreach (var root in preview.UnreadableTargets)
                paths.Add(new CleanupPathRow("无法读取，跳过", root));
        }
        if (preview.SkippedCount > 0)
            notes.Add($"{preview.SkippedCount} 个目标或条目未通过安全检查。");
        paths.AddRange(preview.Entries.Select(path => new CleanupPathRow(path.IsDirectory ? "整个目录" : "文件", path.Path)));

        var onlyPaths = rule.RequiresAdmin ? null : preview.Entries.Select(path => path.Path).ToHashSet(StringComparer.Ordinal);
        var pathSummary = rule.RequiresAdmin && preview.Entries.Count == 0 ? "查看规则范围"
            : preview.Entries.Count == 0 ? "无可清理路径" : $"{preview.Entries.Count} 条路径";
        var canExecute = rule.RequiresAdmin ? !rule.PerFile : preview.Entries.Count > 0;
        return new CleanupConfirmationRow(suggestion, onlyPaths, canExecute,
            pathSummary, string.Join(" ", notes), paths);
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
