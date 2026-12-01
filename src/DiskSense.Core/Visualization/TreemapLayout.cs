namespace DiskSense.Core.Visualization;

/// <summary>矩形（左上角 + 宽高，单位为像素/任意长度单位）。</summary>
public readonly record struct TreemapRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
}

/// <summary>布局输入：一个待铺满矩形的权重（通常是字节数）。</summary>
public sealed record TreemapEntry(string Key, double Weight);

/// <summary>布局输出：某个 Key 占到的矩形。</summary>
public sealed record TreemapCellRect(string Key, TreemapRect Rect);

/// <summary>
/// Squarified treemap 布局（Bruls/Huizing/van Wijk 1999）。
///
/// 约定：权重按面积等比映射到 <paramref name="bounds"/>，只做几何，不关心业务含义；
/// 权重非正 / NaN / 无穷的条目直接丢弃（不会产生面积为 0 的碎块）。
/// 纯函数、确定性：同一组输入（含乱序）输出完全一致，便于测试与快照比对。
/// </summary>
public static class TreemapLayout
{
    /// <summary>最短边小于此值时不做布局（避免除零与无意义的细碎块）。</summary>
    private const double MinSide = 1e-9;

    public static IReadOnlyList<TreemapCellRect> Squarify(
        IReadOnlyList<TreemapEntry> entries, TreemapRect bounds)
    {
        var result = new List<TreemapCellRect>();
        if (!(bounds.Width > MinSide) || !(bounds.Height > MinSide)) return result;

        var items = new List<(string Key, double Weight)>();
        double totalWeight = 0;
        foreach (var e in entries)
        {
            if (!(e.Weight > 0) || double.IsNaN(e.Weight) || double.IsInfinity(e.Weight)) continue;
            items.Add((e.Key, e.Weight));
            totalWeight += e.Weight;
        }
        if (items.Count == 0) return result;

        // 归一化：权重 → 面积
        double scale = bounds.Width * bounds.Height / totalWeight;

        // 稳定降序：先按权重，再按 Key，保证乱序输入结果一致
        items.Sort((a, b) =>
        {
            int c = b.Weight.CompareTo(a.Weight);
            return c != 0 ? c : string.CompareOrdinal(a.Key, b.Key);
        });

        var free = bounds;
        int index = 0;
        while (index < items.Count)
        {
            // 沿短边铺一行：先确定这一行在哪条边上延伸
            bool verticalRow = free.Width >= free.Height; // 宽 ≥ 高 → 行贴左边竖排
            double side = verticalRow ? free.Height : free.Width; // 行延伸方向的长度

            int rowCount = 1;
            double rowArea = items[index].Weight * scale;
            double worst = WorstRatio(items, index, 1, rowArea, side, scale);

            while (index + rowCount < items.Count)
            {
                double nextArea = rowArea + items[index + rowCount].Weight * scale;
                double nextWorst = WorstRatio(items, index, rowCount + 1, nextArea, side, scale);
                if (nextWorst > worst) break; // 再塞一个会更瘦长，收行
                rowCount++;
                rowArea = nextArea;
                worst = nextWorst;
            }

            double thickness = rowArea / side;
            if (thickness > (verticalRow ? free.Width : free.Height))
                thickness = verticalRow ? free.Width : free.Height; // 浮点兜底，不越界

            double offset = 0;
            for (int k = 0; k < rowCount; k++)
            {
                double area = items[index + k].Weight * scale;
                double length = thickness > MinSide ? area / thickness : 0;
                // 行内最后一个块补齐剩余长度，避免浮点累积留缝
                if (k == rowCount - 1) length = Math.Max(0, side - offset);

                var rect = verticalRow
                    ? new TreemapRect(free.X, free.Y + offset, thickness, length)
                    : new TreemapRect(free.X + offset, free.Y, length, thickness);
                result.Add(new TreemapCellRect(items[index + k].Key, rect));
                offset += length;
            }

            if (verticalRow)
                free = new TreemapRect(free.X + thickness, free.Y, Math.Max(0, free.Width - thickness), free.Height);
            else
                free = new TreemapRect(free.X, free.Y + thickness, free.Width, Math.Max(0, free.Height - thickness));

            index += rowCount;
        }

        return result;
    }

    /// <summary>
    /// 当前行的最差长宽比：max(side²·max/(S²), S²/(side²·min))。
    /// 值越小越接近正方形；squarified 就是贪心地让这个值最小。
    /// </summary>
    private static double WorstRatio(
        List<(string Key, double Weight)> items, int start, int count,
        double rowArea, double side, double scale)
    {
        double max = 0, min = double.MaxValue;
        for (int k = 0; k < count; k++)
        {
            double a = items[start + k].Weight * scale;
            if (a > max) max = a;
            if (a < min) min = a;
        }
        if (rowArea <= MinSide || side <= MinSide || min <= MinSide) return double.MaxValue;
        double s2 = side * side;
        return Math.Max(s2 * max / (rowArea * rowArea), rowArea * rowArea / (s2 * min));
    }
}
