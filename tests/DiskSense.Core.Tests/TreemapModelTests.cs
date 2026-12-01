using DiskSense.Core.Classification;
using DiskSense.Core.Models;
using DiskSense.Core.Visualization;
using Xunit;

namespace DiskSense.Core.Tests;

/// <summary>
/// DirNode → 色块的规则：长尾折叠、跳过不可见节点、占比口径、下钻资格。
/// 这些是"图上的面积 = 磁盘上真实占用"的前提。
/// </summary>
public class TreemapModelTests
{
    private static DirNode Node(string path, long bytes, params DirNode[] children)
    {
        var n = new DirNode { Name = Path.GetFileName(path), Path = path };
        n.AllocatedSize = bytes;
        n.LogicalSize = bytes;
        n.FileCount = 1;
        foreach (var c in children)
        {
            c.Parent = n;
            n.Children.Add(c);
        }
        return n;
    }

    private static KnownPaths Known() => new()
    {
        SystemRoot = @"C:\Windows",
        UserProfile = @"C:\Users\tester",
        ProgramFiles = @"C:\Program Files",
        ProgramFilesX86 = @"C:\Program Files (x86)",
        ProgramData = @"C:\ProgramData",
        LocalAppData = @"C:\Users\tester\AppData\Local",
        RoamingAppData = @"C:\Users\tester\AppData\Roaming",
        Desktop = @"C:\Users\tester\Desktop",
        Documents = @"C:\Users\tester\Documents",
        Pictures = @"C:\Users\tester\Pictures",
        Videos = @"C:\Users\tester\Videos",
        Music = @"C:\Users\tester\Music",
        Downloads = @"C:\Users\tester\Downloads",
        OneDrive = null,
    };

    [Fact]
    public void Empty_Focus_Returns_No_Cells()
    {
        var root = Node(@"D:\", 0);
        Assert.Empty(TreemapModel.Build(root, null));
    }

    [Fact]
    public void Fractions_Sum_To_One_When_Nothing_Is_Folded()
    {
        var root = Node(@"D:\",
            1000,
            Node(@"D:\a", 500),
            Node(@"D:\b", 300),
            Node(@"D:\c", 200));

        var cells = TreemapModel.Build(root, null);
        Assert.Equal(3, cells.Count);
        Assert.Equal(1.0, cells.Sum(c => c.Fraction), 6);
        Assert.Equal(500, cells[0].Bytes); // 降序：最大块在最前
        Assert.Equal("a", cells[0].Name);
    }

    [Fact]
    public void Long_Tail_Is_Folded_Into_One_Aggregate_Cell()
    {
        var children = Enumerable.Range(1, 10)
            .Select(i => Node($@"D:\d{i}", i * 10L))
            .ToArray();
        var root = Node(@"D:\", 550, children); // 10+20+…+100 = 550

        var cells = TreemapModel.Build(root, null, maxCells: 4);

        Assert.Equal(4, cells.Count);
        Assert.Equal(3, cells.Count(c => !c.IsAggregate));

        var tail = cells.Single(c => c.IsAggregate);
        Assert.Equal(7, tail.MergedCount);
        Assert.Equal(10 + 20 + 30 + 40 + 50 + 60 + 70, tail.Bytes); // d1..d7 被折叠
        Assert.Equal(550, cells.Sum(c => c.Bytes)); // 折叠不丢字节
        Assert.True(tail.Fraction > 0);
        Assert.False(tail.CanDrill); // 聚合块不可下钻
    }

    [Fact]
    public void MaxCells_Not_Exceeded_For_Huge_Fanout()
    {
        var children = Enumerable.Range(1, 300).Select(i => Node($@"D:\d{i}", i)).ToArray();
        var root = Node(@"D:\", children.Sum(c => c.AllocatedSize), children);

        var cells = TreemapModel.Build(root, null, maxCells: TreemapModel.DefaultMaxCells);

        Assert.Equal(TreemapModel.DefaultMaxCells, cells.Count);
        Assert.Equal(300 - (TreemapModel.DefaultMaxCells - 1), cells[^1].MergedCount);
    }

    [Fact]
    public void ReparsePoints_And_Zero_Size_Children_Are_Skipped()
    {
        var junction = Node(@"D:\link", 999);
        junction.IsReparsePoint = true;
        var empty = Node(@"D:\empty", 0);

        var root = Node(@"D:\", 100, Node(@"D:\real", 100), junction, empty);

        var cells = TreemapModel.Build(root, null);

        var only = Assert.Single(cells);
        Assert.Equal("real", only.Name);
        Assert.Equal(1.0, only.Fraction, 6);
    }

    [Fact]
    public void CanDrill_Only_For_Dirs_With_Real_Subdirs()
    {
        var leaf = Node(@"D:\leaf", 100); // 没有子目录
        var parent = Node(@"D:\branch", 250, Node(@"D:\branch\kid", 250));

        var root = Node(@"D:\", 350, leaf, parent);
        var cells = TreemapModel.Build(root, null);

        var branch = cells.Single(c => c.Name == "branch");
        var leafCell = cells.Single(c => c.Name == "leaf");
        Assert.True(branch.HasChildren);
        Assert.True(branch.CanDrill);
        Assert.False(leafCell.HasChildren);
        Assert.False(leafCell.CanDrill);
    }

    [Fact]
    public void Category_Comes_From_Path_Classification()
    {
        var root = Node(@"C:\",
            1000,
            Node(@"C:\Users\tester\Desktop\big.iso", 600),
            Node(@"C:\Users\tester\.nuget\packages", 400));

        var cells = TreemapModel.Build(root, Known());

        var personal = cells.Single(c => c.Bytes == 600);
        var devCache = cells.Single(c => c.Bytes == 400);
        Assert.Equal(FileCategory.Personal, personal.Category);
        Assert.Equal(FileCategory.DevCache, devCache.Category);
    }

    [Fact]
    public void Without_KnownPaths_Everything_Falls_Back_To_Other()
    {
        var root = Node(@"D:\", 100, Node(@"D:\x", 100));

        var cells = TreemapModel.Build(root, null);

        Assert.All(cells, c => Assert.Equal(FileCategory.Other, c.Category));
    }

    [Fact]
    public void Inaccessible_And_Cloud_Flags_Surface_On_Cell()
    {
        var bad = Node(@"D:\bad", 100);
        bad.IsInaccessible = true;
        bad.HasCloudPlaceholders = true;
        var root = Node(@"D:\", 100, bad);

        var cells = TreemapModel.Build(root, null);

        var only = Assert.Single(cells);
        Assert.Contains("不可访问", only.Flags);
        Assert.Contains("云占位符", only.Flags);
    }
}
