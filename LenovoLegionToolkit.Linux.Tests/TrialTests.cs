using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LenovoLegionToolkit.Tuning;
using Xunit;

namespace LenovoLegionToolkit.Linux.Tests;

public class TrialTests
{
    private readonly List<string> _calls = [];

    [Fact]
    public void KeepsWhenTheUserSaysSo()
    {
        Assert.True(Run(new StringReader("keep\n")));
        Assert.Equal(["apply"], _calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("no\n")]
    public void UndoesOnAnyOtherAnswerOrAClosedInput(string answer)
    {
        Assert.False(Run(new StringReader(answer)));
        Assert.Equal(["apply", "undo"], _calls);
    }

    [Fact]
    public void UndoesWhenCancelledWhileWaiting()
    {
        using var stop = new CancellationTokenSource(100);
        Assert.False(Run(new SilentReader(), stop.Token));
        Assert.Equal(["apply", "undo"], _calls);
    }

    [Fact]
    public void UndoesWhenTheTerminalIsGone()
    {
        Assert.False(Trial.Run(TuningKind.GpuOverclock, () => _calls.Add("apply"), () => _calls.Add("undo"), new StringReader(""), new BrokenWriter(), null, default));
        Assert.Equal(["apply", "undo"], _calls);
    }

    [Fact]
    public void ReportsAFailedApplyWithoutUndoingIt()
    {
        Assert.Throws<CommandException>(() => Trial.Run(TuningKind.GpuOverclock, () => throw new CommandException("x"), () => _calls.Add("undo"), new StringReader("keep\n"), TextWriter.Null, null, default));
        Assert.Empty(_calls);
    }

    private bool Run(TextReader input, CancellationToken stop = default) =>
        Trial.Run(TuningKind.GpuOverclock, () => _calls.Add("apply"), () => _calls.Add("undo"), input, TextWriter.Null, null, stop);

    private sealed class SilentReader : TextReader
    {
        public override string? ReadLine()
        {
            Thread.Sleep(Timeout.Infinite);
            return null;
        }
    }

    private sealed class BrokenWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("Input/output error");
    }
}
