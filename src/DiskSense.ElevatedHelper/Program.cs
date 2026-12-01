using System.IO.Pipes;
using System.Security.Principal;
using DiskSense.Core.Cleanup;

namespace DiskSense.ElevatedHelper;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("提权助手必须以管理员身份运行。");

            var job = ElevatedJob.Parse(args);
            using var pipe = new NamedPipeClientStream(".", job.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            using var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(handshake.Token);
            ElevatedJob.VerifyServer(pipe, job, Environment.ProcessPath ?? "");
            await ElevatedJob.RequireAuthorizationAsync(pipe, handshake.Token);

            ElevatedReply reply;
            try
            {
                reply = new ElevatedReply(CleanupService.ExecuteApprovedAction(job.ActionId), null);
            }
            catch (Exception ex)
            {
                reply = new ElevatedReply(null, ex.Message);
            }

            using var output = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ElevatedJob.WriteReplyAsync(pipe, reply, output.Token);
            return reply.Report is { OverallOk: true } ? 0 : reply.Report is not null ? 3 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"提权助手拒绝或未完成请求：{ex.Message}");
            return 1;
        }
    }
}
