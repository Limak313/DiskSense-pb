using System.IO.Pipes;
using DiskSense.Core.Cleanup;
using DiskSense.Core.Rules;
using Xunit;

namespace DiskSense.Core.Tests;

public sealed class ElevatedJobStoreTests
{
    [Theory]
    [InlineData("windows-temp")]
    [InlineData("windows-update-cache")]
    [InlineData("hibernate-file")]
    [InlineData("winsxs-cleanup")]
    public void ActionsRoundTripAsSelectors(string action)
    {
        var job = new ElevatedJob(action, Guid.NewGuid(), Environment.ProcessId);
        Assert.Equal(job, ElevatedJob.Parse(job.Arguments));
    }

    [Theory]
    [InlineData("empty-recycle-bin")]
    [InlineData("restore-points")]
    [InlineData("docker-prune")]
    [InlineData("custom")]
    public void NonApprovedActionsAreRejected(string action)
    {
        var job = new ElevatedJob(action, Guid.NewGuid(), Environment.ProcessId);
        Assert.Throws<InvalidDataException>(() => ElevatedJob.Parse(job.Arguments));
    }

    [Fact]
    public void LegacyAndMalformedRequestsAreRejected()
    {
        var valid = new ElevatedJob("windows-temp", Guid.NewGuid(), Environment.ProcessId);
        Assert.Throws<InvalidDataException>(() => ElevatedJob.Parse([]));
        Assert.Throws<InvalidDataException>(() => ElevatedJob.Parse(["old-manifest.json"]));
        Assert.Throws<InvalidDataException>(() => ElevatedJob.Parse([.. valid.Arguments, "extra"]));
        Assert.Throws<InvalidDataException>(() => ElevatedJob.Parse((valid with { PipeId = Guid.Empty }).Arguments));
        Assert.Throws<InvalidDataException>(() => ElevatedJob.Parse((valid with { CallerPid = 0 }).Arguments));
    }

    [Fact]
    public void ActualProcessMustBeAMatchingFrontend()
    {
        var job = new ElevatedJob("windows-temp", Guid.NewGuid(), Environment.ProcessId);
        var helper = Path.Combine(AppContext.BaseDirectory, "DiskSense.ElevatedHelper.exe");
        Assert.Throws<InvalidDataException>(() => job.ValidateCaller(Environment.ProcessId + 1, helper));
        Assert.Throws<InvalidDataException>(() => job.ValidateCaller(Environment.ProcessId, helper));
    }

    [Fact]
    public void BuiltInRuleMatchesDistributionAndRejectsModifiedDefinition()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "rules");
        var rules = RuleEngine.LoadFromDirectory(path);
        var rule = Assert.Single(rules, r => r.Id == "windows-temp");
        ElevatedActions.ValidateRequest(rule, forcePermanent: false);
        Assert.Throws<InvalidOperationException>(() => ElevatedActions.ValidateRequest(rule, forcePermanent: true));

        rule.Targets.Add(new RuleTarget { Path = Path.GetTempPath(), Mode = "contents" });
        Assert.Throws<InvalidOperationException>(() => ElevatedActions.ValidateRequest(rule, forcePermanent: false));
    }

    [Fact]
    public void ModifiedOrCustomCommandCannotReachExecution()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "rules");
        var rule = Assert.Single(RuleEngine.LoadFromDirectory(path), r => r.Id == "hibernate-file");
        ElevatedActions.ValidateRequest(rule, forcePermanent: false);
        var approvedLaunch = ElevatedActions.CommandFor(rule.Id);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "powercfg.exe"), approvedLaunch.FileName);
        Assert.Equal(["/h", "off"], approvedLaunch.ArgumentList.ToArray());

        rule.Command = "unapproved command";
        Assert.Throws<InvalidOperationException>(() => CleanupService.ExecuteRule(rule, false, default));
        rule.Id = "custom";
        rule.RequiresAdmin = false;
        Assert.Throws<InvalidOperationException>(() => CleanupService.ExecuteRule(rule, false, default));
    }

    [Fact]
    public void WindowsTargetComesFromTheKnownFolder()
    {
        var original = Environment.GetEnvironmentVariable("SystemRoot");
        try
        {
            Environment.SetEnvironmentVariable("SystemRoot", Path.GetTempPath());
            var rule = ElevatedActions.Resolve("windows-temp");
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
                Assert.Single(rule.Targets).Path, ignoreCase: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SystemRoot", original);
        }
    }

    [Fact]
    public async Task PipeChecksKernelPeerAndRoundTripsEachResult()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var job = new ElevatedJob("windows-temp", Guid.NewGuid(), Environment.ProcessId);
        using var server = new NamedPipeServerStream(job.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        using var client = new NamedPipeClientStream(".", job.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var authorize = ElevatedJob.AuthorizeAsync(server, Environment.ProcessId, deadline.Token);
        await client.ConnectAsync(deadline.Token);
        await Task.WhenAll(authorize, ElevatedJob.RequireAuthorizationAsync(client, deadline.Token));
        Assert.Throws<InvalidDataException>(() => ElevatedJob.VerifyServer(client, job,
            Path.Combine(AppContext.BaseDirectory, "DiskSense.ElevatedHelper.exe")));

        var report = new CleanupReport { RuleId = job.ActionId, RuleTitle = "test", Mode = "recycle", OkCount = 1 };
        report.Items.Add(new CleanupItemResult { Path = "test.tmp", Ok = true, Bytes = 100 });
        var readReply = ElevatedJob.ReadReplyAsync(server, deadline.Token);
        await ElevatedJob.WriteReplyAsync(client, new ElevatedReply(report, null), deadline.Token);
        client.Close();
        var reply = await readReply;
        Assert.Null(reply.Error);
        Assert.Equal("recycle", reply.Report!.Mode);
        Assert.Equal("test.tmp", Assert.Single(reply.Report.Items).Path);
    }

    [Fact]
    public async Task PipeRejectsUnexpectedPeerWithoutAuthorization()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var job = new ElevatedJob("windows-temp", Guid.NewGuid(), Environment.ProcessId);
        using var server = new NamedPipeServerStream(job.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        using var client = new NamedPipeClientStream(".", job.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var authorize = ElevatedJob.AuthorizeAsync(server, Environment.ProcessId + 1, deadline.Token);
        await client.ConnectAsync(deadline.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => authorize);
        server.Dispose();
        await Assert.ThrowsAsync<InvalidDataException>(() => ElevatedJob.RequireAuthorizationAsync(client, deadline.Token));
    }
}
