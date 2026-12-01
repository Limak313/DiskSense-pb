using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskSense.App.ViewModels;

namespace DiskSense.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private DirectoryAllocationWindow? _allocationWindow;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) => _vm.LoadedCommand.Execute(null);
    }

    /// <summary>空间地图：点击可下钻的色块 → 换焦点目录（布局在后台算）。</summary>
    private async void OnTreemapCellActivated(object? sender, DiskSense.Core.Visualization.TreemapCell cell)
        => await _vm.ActivateTreemapCellAsync(cell);

    private async void OnMeasureTreeDirectory(object sender, RoutedEventArgs e)
    {
        if (DirectoryTree.SelectedItem is DirNodeVM { AllocationPath: { } path } directory)
            await InspectDirectoryAsync(path, directory.EstimatedAllocatedBytes);
    }

    private async void OnMeasureTreemapDirectory(object sender, RoutedEventArgs e)
    {
        if (_vm.TreemapFocus is { } directory)
            await InspectDirectoryAsync(directory.Path, directory.AllocatedSize);
    }

    private void OnTreemapCellContextRequested(object? sender, DiskSense.Core.Visualization.TreemapCell cell)
    {
        var action = new MenuItem { Header = "核查实际占用" };
        action.Click += async (_, _) => await InspectDirectoryAsync(cell.Path, cell.Bytes);
        var menu = new ContextMenu
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            PlacementTarget = TreemapMap,
            Items = { action },
        };
        menu.IsOpen = true;
    }

    private async Task InspectDirectoryAsync(string path, long estimate)
    {
        if (_allocationWindow is null)
        {
            var window = new DirectoryAllocationWindow { Owner = this };
            window.Closed += (_, _) => _allocationWindow = null;
            _allocationWindow = window;
            window.Show();
        }
        _allocationWindow.Activate();
        await _allocationWindow.InspectAsync(path, estimate);
    }

    /// <summary>目录树懒加载：展开时才填充子节点（排序后台、每批 2k）。</summary>
    private async void OnTreeItemExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { Header: DirNodeVM vm })
        {
            try
            {
                await vm.LoadChildrenAsync();
            }
            catch (Exception ex)
            {
                // 目录树是只读展示，单次展开失败不应把整个窗口打崩
                System.Diagnostics.Debug.WriteLine($"目录树展开失败: {ex}");
            }
        }
    }

    /// <summary>点击目录树空白处：清除选中。</summary>
    private void OnTreeBackgroundMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (VisualUpstreamIs<TreeViewItem>(e.OriginalSource as DependencyObject))
            return; // 点在节点上，走默认选中逻辑
        if (sender is TreeView tv)
        {
            ClearTreeSelection(tv);
            tv.Focus();
        }
    }

    /// <summary>点击列表空白处：清除选中。</summary>
    private void OnListBackgroundMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (VisualUpstreamIs<ListBoxItem>(e.OriginalSource as DependencyObject))
            return;
        if (sender is ListBox lb)
        {
            lb.SelectedIndex = -1;
            e.Handled = false;
        }
    }

    private static bool VisualUpstreamIs<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T) return true;
            source = source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private static void ClearTreeSelection(ItemsControl parent)
    {
        foreach (var item in (IEnumerable)parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem tvi)
            {
                tvi.IsSelected = false;
                ClearTreeSelection(tvi);
            }
        }
    }
}
