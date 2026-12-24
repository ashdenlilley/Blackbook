using Xunit;

namespace LenovoLegionToolkit.Tuning.Tests;

public class TuningRangeTests
{
    private static TuningRange Range(int min, int max, int step = 1, int[]? steps = null, int? defaultValue = null) =>
        new(min, max, step, steps ?? [], defaultValue);

    [Theory]
    [InlineData(55, TuningCheck.Valid)]
    [InlineData(100, TuningCheck.Valid)]
    [InlineData(175, TuningCheck.Valid)]
    [InlineData(54, TuningCheck.OutOfRange)]
    [InlineData(176, TuningCheck.OutOfRange)]
    [InlineData(-1, TuningCheck.OutOfRange)]
    public void ChecksMinAndMax(int value, TuningCheck expected) => Assert.Equal(expected, Range(55, 175).Check(value));

    [Theory]
    [InlineData(12, TuningCheck.Valid)] // min + 5
    [InlineData(15, TuningCheck.Valid)] // multiple of 5
    [InlineData(31, TuningCheck.Valid)] // max
    [InlineData(13, TuningCheck.OffStep)]
    public void ChecksStep(int value, TuningCheck expected) => Assert.Equal(expected, Range(7, 31, 5).Check(value));

    [Theory]
    [InlineData(28, TuningCheck.Valid)]
    [InlineData(56, TuningCheck.Valid)]
    [InlineData(40, TuningCheck.OutOfRange)]
    public void ChecksDiscreteSteps(int value, TuningCheck expected) => Assert.Equal(expected, Range(0, 0, 0, [28, 56]).Check(value));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 5)]
    public void ReportsUnknownRange(int min, int max) => Assert.Equal(TuningCheck.UnknownRange, Range(min, max).Check(7));

    [Fact]
    public void AcceptsFirmwareDefaultOutsideRange()
    {
        var range = Range(10, 20, defaultValue: 25);

        Assert.Equal(TuningCheck.Valid, range.Check(25));
        Assert.Equal(TuningCheck.OutOfRange, range.Check(24));
    }

    [Fact]
    public void OffsetsWidenRange()
    {
        var range = Range(10, 20).WithOffsets(-15, 5);

        Assert.Equal(TuningCheck.Valid, range.Check(0));
        Assert.Equal(TuningCheck.Valid, range.Check(25));
        Assert.Equal(TuningCheck.OutOfRange, range.Check(-1));
        Assert.Equal(TuningCheck.OutOfRange, range.Check(26));
    }

    [Fact]
    public void OffsetsDoNotOverflowOrMakeUnknownRangeKnown()
    {
        Assert.Equal(TuningCheck.OutOfRange, Range(10, 20).WithOffsets(0, int.MaxValue).Check(9));
        Assert.Equal(TuningCheck.UnknownRange, Range(0, 0).WithOffsets(0, 5).Check(3));
        Assert.Equal(TuningCheck.OutOfRange, Range(0, 0, 0, [28]).WithOffsets(0, 5).Check(30));
    }
}
