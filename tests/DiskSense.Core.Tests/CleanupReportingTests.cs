using System.Security.AccessControl;
using System.Security.Principal;
using DiskSense.Core.Cleanup;
using DiskSense.Core.Rules;
using Xunit;

namespace DiskSense.Core.Tests;

public sealed class CleanupReportingTests
{
    [Theory]
    [InlineData("safe", "delete-recycle", false, true)]
    [InlineData("safe", "delete-recycle", true, false)]
    [InlineData("safe", "delete-permanent", false, false)]
    [InlineData("safe", "empty-recycle-bin", false, false)]
    [InlineData("safe", "command", false, false)]
    [InlineData("cautious", "delete-recycle", false, false)]
    public void SafeBatch_RequiresAReversibleSafeRuleWithNoIndividualSelection(
        string category, string action, bool perFile, bool expected)
    {
        var rule = new CleanupRule { Category = category, Action = action, PerFile = perFile };
        Assert.Equal(expected, rule.CanIncludeInSafeBatch);
    }

    [Theory]
    [InlineData("contents")]
    [InlineData("file")]
    public void RecycleEstimate_DistinguishesZeroByteFilesFromMissingTargets(string mode)
    {
        var directory = Directory.CreateTempSubdirectory("disksense-selection-");
        try
        {
            var file = Path.Combine(directory.FullName, "zero.tmp");
            var rule = new CleanupRule
            {
                Targets = [new RuleTarget { Path = mode == "file" ? file : directory.FullName, Mode = mode }],
            };
            Assert.False(RuleEngine.Evaluate(rule, elevated: false).HasCleanupCandidates);

            File.WriteAllBytes(file, []);
            var estimate = RuleEngine.Evaluate(rule, elevated: false);
            Assert.True(estimate.HasCleanupCandidates);
            Assert.Equal(1, estimate.FileCount);
            Assert.Equal(0, estimate.TotalBytes);
            Assert.Equal("0 B", estimate.EstimatedSizeText);
        }
        finally
        {
            TestTrees.TryDeleteTree(directory.FullName);
        }
    }

    [Fact]
    public void RecycleEstimate_DistinguishesProtectedTargetsFromEmptyTargets()
    {
        var directory = Directory.CreateTempSubdirectory("disksense-protected-selection-");
        try
        {
            var rule = new CleanupRule
            {
                RequiresAdmin = true,
                Targets = [new RuleTarget { Path = directory.FullName }],
            };
            var empty = RuleEngine.Evaluate(rule, elevated: false);
            Assert.False(empty.HasCleanupCandidates);
            Assert.False(empty.EstimateRequiresElevation);

            using var identity = WindowsIdentity.GetCurrent();
            var originalAcl = directory.GetAccessControl(AccessControlSections.Access);
            var restrictedAcl = directory.GetAccessControl(AccessControlSections.Access);
            restrictedAcl.AddAccessRule(new FileSystemAccessRule(
                identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
            try
            {
                directory.SetAccessControl(restrictedAcl);
                var blocked = RuleEngine.Evaluate(rule, elevated: false);
                Assert.False(blocked.HasCleanupCandidates);
                Assert.True(blocked.EstimateRequiresElevation);
                Assert.Contains("体积未知", blocked.EstimatedSizeText);
            }
            finally
            {
                directory.SetAccessControl(originalAcl);
            }
        }
        finally
        {
            TestTrees.TryDeleteTree(directory.FullName);
        }
    }

    [Fact]
    public void CleanupResult_SeparatesMovedBytesFromDeletionAndMeasuredSpace()
    {
        const long gib = 1L << 30;
        var totals = new CleanupTotals();
        totals.Add(RuleAction.Recycle, Report(gib));
        Assert.Equal(gib, totals.RecycledBytes);
        Assert.Equal(0, totals.PermanentlyDeletedBytes);
        Assert.Contains("已移入回收站 1.0 GB", totals.Describe());

        var rule = new CleanupRule { Action = "delete-recycle" };
        totals.Add(rule.EffectiveAction(forcePermanent: true), Report(128));
        totals.Add(RuleAction.EmptyRecycleBin, Report(0));
        Assert.Equal(128, totals.PermanentlyDeletedBytes);
        Assert.True(totals.RecycleBinEmptied);

        var before = new Dictionary<string, long> { [@"C:\"] = gib, [@"D:\"] = gib, [@"E:\"] = gib };
        var after = new Dictionary<string, long> { [@"C:\"] = gib, [@"D:\"] = gib - 64 };
        var changes = VolumeFreeSpace.DescribeChange(before, after);
        Assert.Contains(@"C:\ 0 B", changes);
        Assert.Contains(@"D:\ -64 B", changes);
        Assert.DoesNotContain(@"E:\", changes);
    }

    private static CleanupReport Report(long bytes)
        => new() { RuleId = "test", RuleTitle = "test", Mode = "elevated", BytesDeleted = bytes, OkCount = 1 };
}
