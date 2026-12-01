using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DiskSense.Core.Cleanup;

/// <summary>提权请求仅携带已知动作 ID、一次性管道 ID 和调用进程 ID。</summary>
internal sealed record ElevatedJob(string ActionId, Guid PipeId, int CallerPid)
{
    private const string Protocol = "--cleanup-v2";
    private const byte Ready = 1;
    private static readonly JsonSerializerOptions ReplyOptions = new()
    {
        PreferredObjectCreationHandling = System.Text.Json.Serialization.JsonObjectCreationHandling.Populate,
    };
    internal string PipeName => $"DiskSense-cleanup-{PipeId:N}";

    internal string[] Arguments => [Protocol, ActionId, PipeId.ToString("N"), CallerPid.ToString(CultureInfo.InvariantCulture)];

    internal static ElevatedJob Parse(string[] args)
    {
        if (args is not [Protocol, var action, var pipe, var pid] || !ElevatedActions.IsAllowed(action) ||
            !Guid.TryParseExact(pipe, "N", out var id) || id == Guid.Empty ||
            !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var caller) || caller <= 0)
            throw new InvalidDataException("提权请求格式无效或动作未启用。");
        return new ElevatedJob(action, id, caller);
    }

    internal static string? HelperFor(string callerPath)
    {
        var directory = Path.GetDirectoryName(callerPath);
        var name = Path.GetFileName(callerPath);
        var cli = name.Equals("disksense.exe", StringComparison.OrdinalIgnoreCase);
        if (directory is null || (!cli && !name.Equals("DiskSense.App.exe", StringComparison.OrdinalIgnoreCase)))
            return null;

        var local = Path.Combine(directory, "DiskSense.ElevatedHelper.exe");
        if (File.Exists(local)) return local;

        // 开发布局仅允许当前配置下对应的兄弟项目；安装包和便携版始终在同一目录。
        var project = new DirectoryInfo(directory);
        if (project.Name != "net10.0-windows" || project.Parent is not { Name: "Debug" or "Release" } config ||
            config.Parent is not { Name: "bin", Parent: { } callerProject } ||
            callerProject.Name != (cli ? "DiskSense.Cli" : "DiskSense.App") ||
            callerProject.Parent is not { } source)
            return null;
        var development = Path.Combine(source.FullName, "DiskSense.ElevatedHelper", "bin", config.Name,
            project.Name, "DiskSense.ElevatedHelper.exe");
        return File.Exists(development) ? development : null;
    }

    internal void ValidateCaller(int pipeServerPid, string helperPath)
    {
        if (pipeServerPid != CallerPid || !Path.IsPathFullyQualified(helperPath))
            throw new InvalidDataException("提权管道与调用进程不一致。");

        using var self = Process.GetCurrentProcess();
        using var caller = Process.GetProcessById(CallerPid);
        var actualPath = caller.MainModule?.FileName;
        if (actualPath is null || !string.Equals(HelperFor(actualPath), helperPath, StringComparison.OrdinalIgnoreCase) ||
            caller.SessionId != self.SessionId)
            throw new InvalidDataException("提权调用方不属于当前安装。");
    }

    internal static void VerifyServer(NamedPipeClientStream pipe, ElevatedJob job, string helperPath)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
            throw new InvalidDataException("无法识别提权管道调用方。");
        job.ValidateCaller(pid, helperPath);
    }

    internal static async Task AuthorizeAsync(NamedPipeServerStream pipe, int helperPid, CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != helperPid)
            throw new InvalidDataException("提权管道连接不属于本次启动的助手。");
        await pipe.WriteAsync(new byte[] { Ready }, ct).ConfigureAwait(false);
    }

    internal static async Task RequireAuthorizationAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        var ready = new byte[1];
        if (await pipe.ReadAsync(ready, ct).ConfigureAwait(false) != 1 || ready[0] != Ready)
            throw new InvalidDataException("调用方未确认本次提权会话。");
    }

    internal static Task WriteReplyAsync(PipeStream pipe, ElevatedReply reply, CancellationToken ct = default) =>
        JsonSerializer.SerializeAsync(pipe, reply, ReplyOptions, ct);

    internal static async Task<ElevatedReply> ReadReplyAsync(PipeStream pipe, CancellationToken ct) =>
        await JsonSerializer.DeserializeAsync<ElevatedReply>(pipe, ReplyOptions, ct).ConfigureAwait(false)
        ?? throw new InvalidDataException("助手未返回结果。");

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int processId);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int processId);
}

internal sealed record ElevatedReply(CleanupReport? Report, string? Error);
