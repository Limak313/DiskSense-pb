using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using DiskSense.Core.Scanning;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace DiskSense.Core.Tests;

public sealed class DirectoryAllocationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ds-allocation-").FullName;

    [Fact]
    public void HardLinksWithinDirectoryAreCountedOnce()
    {
        var original = Path.Combine(_root, "data.bin");
        var sub = Directory.CreateDirectory(Path.Combine(_root, "nested")).FullName;
        var link = Path.Combine(sub, "link.bin");
        File.WriteAllBytes(original, new byte[65_537]);
        var one = DirectoryAllocation.Measure(_root);
        Assert.True(CreateHardLinkW(link, original, IntPtr.Zero));

        var both = DirectoryAllocation.Measure(_root);

        Assert.Equal(1, both.MeasuredFiles);
        Assert.Equal(1, both.DuplicateHardLinks);
        Assert.Equal(0, both.UnreadableEntries);
        Assert.Equal(65_537, both.LogicalBytes);
        Assert.Equal(one.AllocatedBytes, both.AllocatedBytes);
        Assert.Equal(both.AllocatedBytes, DirectoryAllocation.Measure(sub).AllocatedBytes);
    }

    [Fact]
    public void SparseFileUsesAllocatedRanges()
    {
        const long logicalSize = 32 * 1024 * 1024;
        using (var stream = File.Create(Path.Combine(_root, "sparse.bin")))
        {
            Assert.True(DeviceIoControl(stream.SafeFileHandle, 0x000900C4 /* FSCTL_SET_SPARSE */,
                IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero));
            stream.SetLength(logicalSize);
            var data = new byte[4096];
            Array.Fill(data, (byte)0x5A);
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }

        var measured = DirectoryAllocation.Measure(_root);

        Assert.Equal(1, measured.MeasuredFiles);
        Assert.Equal(0, measured.UnreadableEntries);
        Assert.Equal(logicalSize, measured.LogicalBytes);
        Assert.InRange(measured.AllocatedBytes, 4096, 1024 * 1024);
    }

    [Fact]
    public void CompressedFileUsesCompressedAllocation()
    {
        var path = Path.Combine(_root, "compressed.bin");
        var data = new byte[1024 * 1024];
        Array.Fill(data, (byte)0x5A);
        using (var stream = File.Create(path))
        {
            ushort compression = 1;
            Assert.True(SetCompression(stream.SafeFileHandle, 0x0009C040 /* FSCTL_SET_COMPRESSION */,
                ref compression, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero));
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }

        var measured = DirectoryAllocation.Measure(_root);

        Assert.Equal(FileAttributes.Compressed, File.GetAttributes(path) & FileAttributes.Compressed);
        Assert.Equal(1, measured.MeasuredFiles);
        Assert.Equal(data.Length, measured.LogicalBytes);
        Assert.InRange(measured.AllocatedBytes, 4096, data.Length / 2);
    }

    [Fact]
    public void LinksAndDirectoriesBelowLinksAreNotTraversed()
    {
        var real = Directory.CreateDirectory(Path.Combine(_root, "real")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(real, "nested")).FullName;
        File.WriteAllBytes(Path.Combine(nested, "data.bin"), new byte[65_537]);
        var junction = Path.Combine(_root, "junction");
        using var command = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{junction}\" \"{real}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        Assert.True(command.WaitForExit(10_000));
        Assert.Equal(0, command.ExitCode);

        try
        {
            Assert.Equal(1, DirectoryAllocation.Measure(_root).MeasuredFiles);
            Assert.Throws<IOException>(() => DirectoryAllocation.Measure(junction));
            Assert.Throws<IOException>(() => DirectoryAllocation.Measure(Path.Combine(junction, "nested")));
        }
        finally
        {
            Directory.Delete(junction);
        }
    }

    [Fact]
    public void EmptyDirectoryAndCancellationAreDistinguishable()
    {
        Assert.Equal(new DirectoryAllocationResult(0, 0, 0, 0, 0), DirectoryAllocation.Measure(_root));
        Assert.Throws<OperationCanceledException>(() => DirectoryAllocation.Measure(_root, new CancellationToken(true)));
        Assert.Throws<ArgumentException>(() => DirectoryAllocation.Measure(@"C:"));
    }

    [Fact]
    public void AccessDeniedChildIsReportedAsIncomplete()
    {
        var blocked = Directory.CreateDirectory(Path.Combine(_root, "blocked"));
        File.WriteAllText(Path.Combine(blocked.FullName, "hidden.bin"), "hidden");
        File.WriteAllText(Path.Combine(_root, "visible.bin"), "visible");
        using var identity = WindowsIdentity.GetCurrent();
        var acl = blocked.GetAccessControl();
        var deny = new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        blocked.SetAccessControl(acl);

        try
        {
            var result = DirectoryAllocation.Measure(_root);
            Assert.Equal(1, result.MeasuredFiles);
            Assert.Equal(1, result.UnreadableEntries);
        }
        finally
        {
            acl.RemoveAccessRuleSpecific(deny);
            blocked.SetAccessControl(acl);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint controlCode, IntPtr input,
        uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl")]
    private static extern bool SetCompression(SafeFileHandle handle, uint controlCode, ref ushort input,
        uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
}
