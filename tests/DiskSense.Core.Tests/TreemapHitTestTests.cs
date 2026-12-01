using DiskSense.Core.Visualization;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// 命中测试语义：点落在哪个色块上决定了悬停提示和"单击下钻"的目标。
/// 这条规则放在 Core 就是为了能在没有 GUI 的机器上钉死——本机的合成鼠标
/// 输入进不了窗口，GUI 点击没法稳定自动化，但"点这里应该中哪块"必须可测。
/// </summary>
public class TreemapHitTestTests
{
    private static TreemapCellRect Cell(string key, double x, double y, double w, double h)
        => new(key, new TreemapRect(x, y, w, h));

    [Fact]
    public void Empty_Layout_Returns_MinusOne()
    {
        Assert.Equal(-1, TreemapHitTest.HitIndex([], 10, 10));
    }

    [Fact]
    public void Null_Layout_Returns_MinusOne()
    {
        Assert.Equal(-1, TreemapHitTest.HitIndex(null!, 10, 10));
    }

    [Fact]
    public void Point_Outside_All_Cells_Returns_MinusOne()
    {
        var cells = new[] { Cell("a", 0, 0, 100, 100) };
        Assert.Equal(-1, TreemapHitTest.HitIndex(cells, 200, 50));
        Assert.Equal(-1, TreemapHitTest.HitIndex(cells, 50, -1));
        Assert.Equal(-1, TreemapHitTest.HitIndex(cells, -1, 50));
    }

    [Fact]
    public void Point_Inside_Single_Cell_Returns_Zero()
    {
        var cells = new[] { Cell("a", 0, 0, 100, 100) };
        Assert.Equal(0, TreemapHitTest.HitIndex(cells, 50, 50));
    }

    [Fact]
    public void Edges_Are_Inclusive()
    {
        var cells = new[] { Cell("a", 10, 20, 30, 40) };

        Assert.Equal(0, TreemapHitTest.HitIndex(cells, 10, 20));
        Assert.Equal(0, TreemapHitTest.HitIndex(cells, 40, 60));
        Assert.Equal(-1, TreemapHitTest.HitIndex(cells, 40.5, 60));
        Assert.Equal(-1, TreemapHitTest.HitIndex(cells, 40, 60.5));
    }

    [Fact]
    public void Smaller_Cell_Wins_When_Rects_Overlap()
    {
        // 浮点舍入可能让相邻块边界重合；规则是"小面积优先"，否则指针会停在压着的小块上却选中大块
        var big = Cell("big", 0, 0, 400, 400);
        var small = Cell("small", 100, 100, 40, 40);
        var cells = new[] { big, small };

        Assert.Equal(1, TreemapHitTest.HitIndex(cells, 120, 120));
        Assert.Equal(0, TreemapHitTest.HitIndex(cells, 20, 20));
    }

    [Fact]
    public void NonFinite_Point_Returns_MinusOne()
    {
        var cells = new[] { Cell("a", 0, 0, 100, 100) };
        Assert.Equal(-1, TreemapHitTest.HitIndex(cells, double.NaN, 50));
        Assert.Equal(-1, TreemapHitTest.HitIndex(cells, 50, double.PositiveInfinity));
    }

    [Fact]
    public void Every_Laid_Out_Cell_Is_Hit_At_Its_Center()
    {
        // 布局与命中一起验：真实 squarified 输出里，每个块的中心必须命中它自己
        var entries = new List<TreemapEntry>
        {
            new("a", 500), new("b", 250), new("c", 120), new("d", 60), new("e", 30),
        };
        var bounds = new TreemapRect(0, 0, 800, 600);
        var cells = TreemapLayout.Squarify(entries, bounds);

        Assert.Equal(cells.Count, entries.Count(c => c.Weight > 0));
        for (int i = 0; i < cells.Count; i++)
        {
            var r = cells[i].Rect;
            var cx = r.X + r.Width / 2;
            var cy = r.Y + r.Height / 2;
            Assert.Equal(i, TreemapHitTest.HitIndex(cells, cx, cy));
        }
    }
}
