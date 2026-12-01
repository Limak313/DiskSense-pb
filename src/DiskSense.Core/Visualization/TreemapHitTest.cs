using DiskSense.Core.Visualization;

namespace DiskSense.Core.Visualization;

/// <summary>
/// treemap 命中测试：给定布局结果与一个点，返回命中的色块下标（-1 = 没命中）。
///
/// 放在 Core 而不是控件里，是为了让"点哪个块"这条规则能被单元测试钉死：
/// squarified 布局里大块会包住小块的外接关系并不存在（块之间互不重叠），
/// 但四舍五入后的边界可能重合，所以规则是"最小面积优先"，边界按闭区间算。
/// </summary>
public static class TreemapHitTest
{
    public static int HitIndex(IReadOnlyList<TreemapCellRect> cells, double x, double y)
    {
        if (cells is null || cells.Count == 0) return -1;
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return -1;

        int best = -1;
        double bestArea = double.MaxValue;
        for (int i = 0; i < cells.Count; i++)
        {
            var r = cells[i].Rect;
            if (x < r.X || x > r.Right || y < r.Y || y > r.Bottom) continue;
            if (r.Area < bestArea)
            {
                bestArea = r.Area;
                best = i;
            }
        }
        return best;
    }
}
