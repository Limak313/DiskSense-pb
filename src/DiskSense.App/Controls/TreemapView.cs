using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DiskSense.Core.Classification;
using DiskSense.Core.Utils;
using DiskSense.Core.Visualization;

namespace DiskSense.App.Controls;

/// <summary>
/// 空间地图（treemap）自绘控件：面积按占用大小等比铺满，颜色按类别归因。
///
/// 为什么自绘而不是 ItemsControl + Canvas：一层最多几百个色块，数据到 1001 目录也常见，
/// 走视觉树每个块一个容器在窗口缩放时会明显卡顿；DrawingContext 一次画完，命中测试自己算。
/// 布局逻辑在 Core（<see cref="TreemapLayout"/>），这里只管画和交互。
/// </summary>
public sealed class TreemapView : FrameworkElement
{
    private const double Pad = 1;
    private const double LabelMinWidth = 72;
    private const double LabelMinHeight = 26;
    private const double TwoLineMinHeight = 44;

    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = new();
    private static readonly Pen HoverPen = MakePen(Color.FromRgb(0x11, 0x18, 0x27), 2);
    private static readonly Typeface LabelFace = new("Microsoft YaHei UI");

    private readonly List<TreemapCellRect> _placed = new();
    private readonly List<TreemapCell> _placedCells = new();
    private int _hoverIndex = -1;

    /// <summary>
    /// 悬停提示自己开、自己关，不走 ToolTipService：ToolTip 属性是在鼠标已经进入控件之后
    /// 才按命中块赋值的，而 ToolTipService 的计时器只在 MouseEnter 那一刻启动——那一刻 ToolTip
    /// 还是 null，于是提示永远不弹（2026-11-14 实测确认）。
    /// </summary>
    private readonly ToolTip _hoverTip = new()
    {
        Placement = PlacementMode.Mouse,
        StaysOpen = true,
        IsOpen = false
    };

    /// <summary>诊断用：设置环境变量 DISKSENSE_TREEMAP_TRACE=&lt;文件路径&gt; 后把鼠标/命中事件追加写入。</summary>
    private static readonly string? TracePath = Environment.GetEnvironmentVariable("DISKSENSE_TREEMAP_TRACE");

    private void Trace(string evt, Point p, int index)
    {
        if (string.IsNullOrEmpty(TracePath)) return;
        try
        {
            File.AppendAllText(TracePath,
                $"{DateTime.Now:HH:mm:ss.fff} {evt} pos=({p.X:F1},{p.Y:F1}) size=({ActualWidth:F1},{ActualHeight:F1}) laid={_placed.Count} index={index}\n");
        }
        catch
        {
            // 诊断通道失败不能影响界面
        }
    }

    public TreemapView()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        _hoverTip.PlacementTarget = this;
    }

    /// <summary>当前层的色块（由 ViewModel 提供）。</summary>
    public static readonly DependencyProperty CellsProperty = DependencyProperty.Register(
        nameof(Cells), typeof(IReadOnlyList<TreemapCell>), typeof(TreemapView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnCellsChanged));

    public IReadOnlyList<TreemapCell>? Cells
    {
        get => (IReadOnlyList<TreemapCell>?)GetValue(CellsProperty);
        set => SetValue(CellsProperty, value);
    }

    /// <summary>点击了可以下钻的色块。</summary>
    public event EventHandler<TreemapCell>? CellActivated;
    public event EventHandler<TreemapCell>? CellContextRequested;

    private static void OnCellsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (TreemapView)d;
        view._hoverIndex = -1;
        view._hoverTip.IsOpen = false;
        view.InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRectangle(Brushes.White, null, size);

        _placed.Clear();
        _placedCells.Clear();
        var cells = Cells;
        var bounds = new TreemapRect(Pad, Pad, ActualWidth - 2 * Pad, ActualHeight - 2 * Pad);
        if (cells is null || cells.Count == 0 || bounds.Width < 2 || bounds.Height < 2)
        {
            DrawPlaceholder(dc, size);
            return;
        }

        var entries = new List<TreemapEntry>(cells.Count);
        for (int i = 0; i < cells.Count; i++)
            entries.Add(new TreemapEntry(i.ToString(CultureInfo.InvariantCulture), cells[i].Bytes));

        var layout = TreemapLayout.Squarify(entries, bounds);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        foreach (var placed in layout)
        {
            int index = int.Parse(placed.Key, CultureInfo.InvariantCulture);
            var cell = cells[index];
            var rect = placed.Rect;
            // 右侧/下侧各让 1px 当分隔线，避免相邻同色块糊成一片
            var fill = new Rect(rect.X, rect.Y,
                Math.Max(0, rect.Width - 1), Math.Max(0, rect.Height - 1));
            if (fill.Width <= 0 || fill.Height <= 0) continue;

            _placed.Add(placed);
            _placedCells.Add(cell);
            dc.DrawRectangle(BrushOf(FillColor(cell)), null, fill);

            if (cell.CanDrill && fill.Width >= LabelMinWidth && fill.Height >= LabelMinHeight)
                DrawLabel(dc, fill, cell, dpi);

            if (_placed.Count - 1 == _hoverIndex)
                dc.DrawRectangle(null, HoverPen, fill);
        }
    }

    private static void DrawPlaceholder(DrawingContext dc, Rect size)
    {
        var text = new FormattedText(
            "扫描（或载入快照）后，这里会显示按体积铺满的空间地图",
            CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelFace, 13,
            BrushOf(Color.FromRgb(0x9C, 0xA3, 0xAF)), 1.0)
        {
            MaxTextWidth = Math.Max(80, size.Width - 40),
        };
        dc.DrawText(text, new Point(Math.Max(16, (size.Width - text.Width) / 2),
            Math.Max(16, (size.Height - text.Height) / 2)));
    }

    private static void DrawLabel(DrawingContext dc, Rect fill, TreemapCell cell, double dpi)
    {
        var foreground = BrushOf(cell.IsAggregate
            ? Color.FromRgb(0x33, 0x41, 0x55)
            : Color.FromRgb(0xFF, 0xFF, 0xFF));

        var maxWidth = Math.Max(0, fill.Width - 10);
        var name = new FormattedText(cell.Name, CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, LabelFace, 12, foreground, dpi)
        {
            MaxTextWidth = maxWidth,
            MaxTextHeight = Math.Max(14, fill.Height - 8),
            Trimming = TextTrimming.CharacterEllipsis,
        };
        dc.DrawText(name, new Point(fill.X + 5, fill.Y + 4));

        if (fill.Height >= TwoLineMinHeight)
        {
            var sizeText = new FormattedText(SizeFormat.Human(cell.Bytes), CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, LabelFace, 11, foreground, dpi)
            {
                MaxTextWidth = maxWidth,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            dc.DrawText(sizeText, new Point(fill.X + 5, fill.Y + 4 + name.Height));
        }
    }

    // ---- 交互 ----

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var index = IndexAt(e.GetPosition(this));
        Trace("MOVE", e.GetPosition(this), index);
        if (index != _hoverIndex)
        {
            _hoverIndex = index;
            if (index >= 0)
            {
                _hoverTip.Content = TooltipOf(_placedCells[index]);
                _hoverTip.IsOpen = true;
            }
            else
            {
                _hoverTip.IsOpen = false;
            }
            Cursor = index >= 0 && _placedCells[index].CanDrill ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            _hoverTip.IsOpen = false;
            InvalidateVisual();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var index = IndexAt(e.GetPosition(this));
        Trace("UP", e.GetPosition(this), index);
        if (index >= 0)
        {
            var cell = _placedCells[index];
            if (cell.CanDrill)
            {
                CellActivated?.Invoke(this, cell);
                e.Handled = true;
            }
        }
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var index = IndexAt(e.GetPosition(this));
        if (index >= 0 && !_placedCells[index].IsAggregate)
        {
            _hoverTip.IsOpen = false;
            CellContextRequested?.Invoke(this, _placedCells[index]);
            e.Handled = true;
        }
        base.OnMouseRightButtonUp(e);
    }

    /// <summary>命中最上层（面积最小）的色块；找不到返回 -1。规则在 Core 里并可单测。</summary>
    private int IndexAt(Point p) => TreemapHitTest.HitIndex(_placed, p.X, p.Y);

    private static string TooltipOf(TreemapCell cell)
    {
        var lines = new List<string> { cell.Name };
        if (!cell.IsAggregate)
            lines.Add(cell.Path);
        lines.Add($"{SizeFormat.Human(cell.Bytes)}　占当前层 {cell.Fraction * 100:F1}%");
        lines.Add(cell.IsAggregate
            ? $"{cell.MergedCount} 个目录被折叠在这里"
            : $"{cell.CategoryLabel}　{SizeFormat.Count(cell.FileCount)} 文件 / {SizeFormat.Count(cell.DirCount)} 子目录");
        if (cell.Flags.Length > 0) lines.Add(cell.Flags);
        if (cell.CanDrill) lines.Add("单击下钻");
        return string.Join("\n", lines);
    }

    // ---- 配色 ----

    private static Color FillColor(TreemapCell cell)
    {
        if (cell.IsAggregate) return Color.FromRgb(0xCB, 0xD5, 0xE1);
        return cell.Category switch
        {
            FileCategory.System => Color.FromRgb(0x64, 0x74, 0x8B),
            FileCategory.AppData => Color.FromRgb(0x25, 0x63, 0xEB),
            FileCategory.Personal => Color.FromRgb(0x05, 0x96, 0x69),
            FileCategory.DevCache => Color.FromRgb(0xD9, 0x77, 0x06),
            _ => Color.FromRgb(0x94, 0xA3, 0xB8),
        };
    }

    private static SolidColorBrush BrushOf(Color color)
    {
        if (BrushCache.TryGetValue(color, out var cached)) return cached;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        BrushCache[color] = brush;
        return brush;
    }

    private static Pen MakePen(Color color, double thickness)
    {
        var pen = new Pen(BrushOf(color), thickness);
        pen.Freeze();
        return pen;
    }
}
