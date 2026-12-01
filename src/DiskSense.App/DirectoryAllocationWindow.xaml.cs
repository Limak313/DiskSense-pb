using System.Windows;
using DiskSense.Core.Scanning;
using DiskSense.Core.Utils;

namespace DiskSense.App;

public partial class DirectoryAllocationWindow : Window
{
    private CancellationTokenSource? _measurement;

    public DirectoryAllocationWindow() => InitializeComponent();

    internal async Task InspectAsync(string path, long estimate)
    {
        _measurement?.Cancel();
        using var run = new CancellationTokenSource();
        _measurement = run;

        TargetPath.Text = path;
        ActualLabel.Text = "实际占用";
        SetBytes(Actual, null);
        SetBytes(Estimate, estimate);
        SetBytes(Logical, null);
        Status.Text = "正在读取文件分配信息…";
        Progress.Visibility = Visibility.Visible;
        Dismiss.Content = "取消核查";

        var progress = new Progress<long>(count =>
        {
            if (_measurement == run && !run.IsCancellationRequested)
                Status.Text = $"已核查 {SizeFormat.Count(count)} 个文件…";
        });
        try
        {
            var result = await Task.Run(() => DirectoryAllocation.Measure(path, run.Token, progress), run.Token);
            if (_measurement != run || run.IsCancellationRequested) return;

            ActualLabel.Text = result.UnreadableEntries > 0 ? "已测占用（不完整）" : "实际占用";
            SetBytes(Actual, result.AllocatedBytes);
            SetBytes(Logical, result.LogicalBytes);
            Status.Text = $"已核查 {SizeFormat.Count(result.MeasuredFiles)} 个文件";
            if (result.DuplicateHardLinks > 0)
                Status.Text += $"，已合并 {SizeFormat.Count(result.DuplicateHardLinks)} 个重复硬链接";
            if (result.UnreadableEntries > 0)
                Status.Text += $"，{SizeFormat.Count(result.UnreadableEntries)} 个文件或目录无法读取";
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            if (_measurement == run) Status.Text = "核查已取消";
        }
        catch (Exception ex)
        {
            if (_measurement == run) Status.Text = $"核查失败：{ex.Message}";
        }
        finally
        {
            if (_measurement == run)
            {
                _measurement = null;
                Progress.Visibility = Visibility.Collapsed;
                Dismiss.Content = "关闭";
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        var active = _measurement;
        _measurement = null;
        active?.Cancel();
        base.OnClosed(e);
    }

    private void OnDismiss(object sender, RoutedEventArgs e)
    {
        if (_measurement is { } active)
        {
            active.Cancel();
            Status.Text = "核查已取消";
            Progress.Visibility = Visibility.Collapsed;
            Dismiss.Content = "关闭";
            _measurement = null;
            return;
        }
        Close();
    }

    private static void SetBytes(System.Windows.Controls.TextBlock text, long? bytes)
    {
        text.Text = bytes is { } value ? SizeFormat.Human(value) : "—";
        text.ToolTip = bytes is { } exact ? $"{SizeFormat.Count(exact)} 字节" : null;
    }
}
