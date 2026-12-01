using DiskSense.Core.Rules;
using Xunit;

namespace DiskSense.Core.Tests;

public class TargetExpanderTests : IDisposable
{
    private readonly string _root;

    public TargetExpanderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ds-expander-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }

    [Fact]
    public void NonWildcard_Passes_Through()
    {
        var dir = Path.Combine(_root, "plain");
        Directory.CreateDirectory(dir);
        Assert.Equal([dir], TargetExpander.Expand(dir));
    }

    [Fact]
    public void MiddleSegment_Wildcard_Matches()
    {
        var p1 = Directory.CreateDirectory(Path.Combine(_root, "profiles", "abc.default", "cache2")).FullName;
        var p2 = Directory.CreateDirectory(Path.Combine(_root, "profiles", "xyz.release", "cache2")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "profiles", "abc.default", "other"));

        var matches = TargetExpander.Expand(Path.Combine(_root, "profiles", "*", "cache2")).ToList();

        Assert.Contains(p1, matches);
        Assert.Contains(p2, matches);
        Assert.Equal(2, matches.Count);
    }

    [Fact]
    public void Hidden_Directory_Is_Not_Skipped()
    {
        var hidden = Directory.CreateDirectory(Path.Combine(_root, "profiles", "hid", "cache2"));
        hidden.Attributes |= System.IO.FileAttributes.Hidden;

        var matches = TargetExpander.Expand(Path.Combine(_root, "profiles", "*", "cache2")).ToList();

        Assert.Contains(hidden.FullName, matches);
    }
}
