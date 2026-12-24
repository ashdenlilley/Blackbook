using System.Collections.Generic;
using Xunit;

namespace LenovoLegionToolkit.Tuning.Tests;

public class ProcessStartTextTests
{
    [Theory]
    [InlineData("shutdown", "/s /t 0", "\"shutdown\" /s /t 0")]
    [InlineData(@"C:\My Tools\a.bat", null, @"""C:\My Tools\a.bat""")]
    [InlineData(@"C:\My Tools\a.bat", "  ", @"""C:\My Tools\a.bat""")]
    [InlineData(@"""C:\My Tools\a.exe""", "-x", @"""C:\My Tools\a.exe"" -x")]
    [InlineData(" python ", "\"C:\\my dir\\s.py\" \"a \\\"b\\\"\" 100%", "\"python\" \"C:\\my dir\\s.py\" \"a \\\"b\\\"\" 100%")]
    public void QuotesTheFileAndLeavesArgumentsAlone(string file, string? arguments, string expected) =>
        Assert.Equal(expected, ProcessStartText.CommandLine(file, arguments));

    [Fact]
    public void EnvironmentIsMergedSortedAndTerminated()
    {
        var inherited = new Dictionary<string, string?> { ["windir"] = @"C:\Windows", ["Path"] = "old", ["GONE"] = "x", ["a"] = "" };
        var extra = new Dictionary<string, string?> { ["PATH"] = "new", ["LLT_POWER_MODE"] = "2", ["gone"] = null };

        Assert.Equal("a=\0LLT_POWER_MODE=2\0Path=new\0windir=C:\\Windows\0\0", ProcessStartText.EnvironmentBlock(inherited, extra));
    }

    [Fact]
    public void ValueCannotAddAnotherVariable()
    {
        var extra = new Dictionary<string, string?> { ["LLT_WIFI_SSID"] = "home\0PATH=evil" };

        Assert.Equal("LLT_WIFI_SSID=home\0\0", ProcessStartText.EnvironmentBlock(new Dictionary<string, string?>(), extra));
    }

    [Fact]
    public void EmptyEnvironmentIsStillTerminated() =>
        Assert.Equal("\0", ProcessStartText.EnvironmentBlock(new Dictionary<string, string?>(), null));
}
