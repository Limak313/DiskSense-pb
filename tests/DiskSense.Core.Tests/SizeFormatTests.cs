using DiskSense.Core.Utils;
using Xunit;

namespace DiskSense.Core.Tests;

public class SizeFormatTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1.0 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1024L * 1024 * 1024 * 5, "5.0 GB")]
    [InlineData(1024L * 1024 * 1024 * 1024 * 2, "2.0 TB")]
    public void Human_Formats(long bytes, string expected)
        => Assert.Equal(expected, SizeFormat.Human(bytes));

    [Fact]
    public void Percent_HandlesZeroTotal()
        => Assert.Equal("0%", SizeFormat.Percent(10, 0));
}
