using DiskSense.Core.Visualization;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// Squarified treemap 的几何不变量。这组用例是空间地图的"正确性底线"：
/// 一旦布局越界、重叠或面积与大小脱钩，图上的大小关系就是假的，比画不出来更糟。
/// </summary>
public class TreemapLayoutTests
{
    private static readonly TreemapRect Bounds = new(0, 0, 800, 600);

    private static List<TreemapEntry> Entries(params double[] weights)
        => weights.Select((w, i) => new TreemapEntry($"k{i}", w)).ToList();

    [Fact]
    public void Empty_Input_Yields_No_Cells()
    {
        Assert.Empty(TreemapLayout.Squarify([], Bounds));
    }

    [Fact]
    public void Degenerate_Bounds_Yield_No_Cells()
    {
        var entries = Entries(100, 50);
        Assert.Empty(TreemapLayout.Squarify(entries, new TreemapRect(0, 0, 0, 600)));
        Assert.Empty(TreemapLayout.Squarify(entries, new TreemapRect(0, 0, 800, -5)));
    }

    [Fact]
    public void Single_Entry_Fills_Whole_Bounds()
    {
        var cells = TreemapLayout.Squarify(Entries(42), Bounds);

        var only = Assert.Single(cells);
        Assert.Equal(Bounds.X, only.Rect.X, 6);
        Assert.Equal(Bounds.Y, only.Rect.Y, 6);
        Assert.Equal(Bounds.Width, only.Rect.Width, 6);
        Assert.Equal(Bounds.Height, only.Rect.Height, 6);
    }

    [Fact]
    public void Cells_Stay_Inside_Bounds()
    {
        var cells = TreemapLayout.Squarify(Entries(1000, 500, 250, 125, 60, 30, 15, 7, 3, 1), Bounds);

        Assert.Equal(10, cells.Count);
        foreach (var c in cells)
        {
            Assert.True(c.Rect.X >= Bounds.X - 1e-6, $"{c.Key} 左边界越界: {c.Rect.X}");
            Assert.True(c.Rect.Y >= Bounds.Y - 1e-6, $"{c.Key} 上边界越界: {c.Rect.Y}");
            Assert.True(c.Rect.Right <= Bounds.Right + 1e-6, $"{c.Key} 右边界越界: {c.Rect.Right}");
            Assert.True(c.Rect.Bottom <= Bounds.Bottom + 1e-6, $"{c.Key} 下边界越界: {c.Rect.Bottom}");
            Assert.True(c.Rect.Area >= 0, $"{c.Key} 面积为负");
        }
    }

    [Fact]
    public void Cells_Do_Not_Overlap()
    {
        var rnd = new Random(20261114);
        var weights = Enumerable.Range(0, 40).Select(_ => (double)rnd.Next(1, 5000)).ToArray();
        var cells = TreemapLayout.Squarify(Entries(weights), Bounds);

        for (int i = 0; i < cells.Count; i++)
        for (int j = i + 1; j < cells.Count; j++)
        {
            var a = cells[i].Rect;
            var b = cells[j].Rect;
            double ow = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
            double oh = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
            double overlap = (ow > 0 && oh > 0) ? ow * oh : 0;
            Assert.True(overlap <= 1e-3, $"{cells[i].Key} 与 {cells[j].Key} 重叠 {overlap:F6}");
        }
    }

    [Fact]
    public void Area_Is_Proportional_To_Weight()
    {
        var weights = new double[] { 600, 300, 90, 10 };
        var total = weights.Sum();
        var cells = TreemapLayout.Squarify(Entries(weights), Bounds);

        Assert.Equal(4, cells.Count);
        foreach (var c in cells)
        {
            int idx = int.Parse(c.Key[1..]);
            double expected = weights[idx] / total;
            double actual = c.Rect.Area / Bounds.Area;
            Assert.True(Math.Abs(expected - actual) <= 1e-4,
                $"{c.Key} 面积占比 {actual:F6} 与权重占比 {expected:F6} 不符");
        }
    }

    [Fact]
    public void Every_Entry_Appears_Exactly_Once()
    {
        var cells = TreemapLayout.Squarify(Entries(Enumerable.Range(1, 120).Select(i => (double)i).ToArray()), Bounds);

        Assert.Equal(120, cells.Count);
        Assert.Equal(120, cells.Select(c => c.Key).Distinct().Count());
    }

    [Fact]
    public void Zero_And_Invalid_Weights_Are_Dropped()
    {
        var entries = new List<TreemapEntry>
        {
            new("ok", 100),
            new("zero", 0),
            new("neg", -5),
            new("nan", double.NaN),
            new("inf", double.PositiveInfinity),
        };

        var cells = TreemapLayout.Squarify(entries, Bounds);

        var only = Assert.Single(cells);
        Assert.Equal("ok", only.Key);
        Assert.Equal(Bounds.Width, only.Rect.Width, 6); // 剩下的唯一一块铺满
    }

    [Fact]
    public void Result_Is_Stable_Under_Input_Reordering()
    {
        var entries = Entries(500, 400, 300, 200, 100);
        var ordered = TreemapLayout.Squarify(entries, Bounds);
        var shuffled = TreemapLayout.Squarify(entries.AsEnumerable().Reverse().ToList(), Bounds);

        // Key + 矩形完全一致（顺序也一致：内部按权重/Key 稳定排序）
        Assert.Equal(ordered.Count, shuffled.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            Assert.Equal(ordered[i].Key, shuffled[i].Key);
            Assert.Equal(ordered[i].Rect.X, shuffled[i].Rect.X, 9);
            Assert.Equal(ordered[i].Rect.Y, shuffled[i].Rect.Y, 9);
            Assert.Equal(ordered[i].Rect.Width, shuffled[i].Rect.Width, 9);
            Assert.Equal(ordered[i].Rect.Height, shuffled[i].Rect.Height, 9);
        }
    }

    [Fact]
    public void Equal_Weights_Produce_Near_Square_Cells()
    {
        // squarified 的全部意义就在这条：等权重的块不该被压成细长条
        var cells = TreemapLayout.Squarify(Entries(25, 25, 25, 25), Bounds);

        Assert.Equal(4, cells.Count);
        foreach (var c in cells)
        {
            double aspect = Math.Max(c.Rect.Width / c.Rect.Height, c.Rect.Height / c.Rect.Width);
            Assert.True(aspect <= 2.0, $"{c.Key} 长宽比 {aspect:F3} 过瘦");
        }
    }

    [Fact]
    public void Extreme_Weight_Ratio_Still_Lays_Out_Without_Loss()
    {
        // 1GB 与 1KB 同层：大面积块不能把小块挤没，两者都必须存在且面积仍成比例
        var cells = TreemapLayout.Squarify(Entries(1024 * 1024, 1024, 1), Bounds);

        Assert.Equal(3, cells.Count);
        double total = 1024 * 1024 + 1024 + 1;
        foreach (var c in cells)
        {
            int idx = int.Parse(c.Key[1..]);
            double expected = (idx == 0 ? 1024 * 1024 : idx == 1 ? 1024 : 1) / total;
            Assert.True(Math.Abs(expected - c.Rect.Area / Bounds.Area) <= 1e-4, $"{c.Key} 面积失真");
        }
    }
}
