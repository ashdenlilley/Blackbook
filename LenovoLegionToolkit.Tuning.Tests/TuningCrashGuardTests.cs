using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LenovoLegionToolkit.Tuning.Tests;

public sealed class TuningCrashGuardTests : IDisposable
{
    private static readonly TimeSpan HealthyPeriod = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly FakeTimeProvider _time = new();

    private string MarkerPath => Path.Combine(_directory, "marker");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    // Dropping a guard without ClearAll is what a crash looks like to the next one.
    private TuningCrashGuard Start(bool safeStart = false) => new(MarkerPath, HealthyPeriod, safeStart, _time, ex => throw ex);

    [Fact]
    public void FirstStartDoesNotSkip()
    {
        var guard = Start();

        Assert.False(guard.FoundMarker);
        Assert.False(guard.IsSkipped(TuningKind.CustomMode));
        Assert.False(guard.IsSkipped(TuningKind.GpuOverclock));
    }

    [Fact]
    public void CrashAfterArmSkipsAllKindsOnNextStart()
    {
        using (var crashed = Start())
            crashed.Arm(TuningKind.GpuOverclock);

        var guard = Start();

        Assert.True(guard.FoundMarker);
        Assert.True(guard.IsSkipped(TuningKind.CustomMode));
        Assert.True(guard.IsSkipped(TuningKind.GpuOverclock));
    }

    [Fact]
    public void TrialEndsSkipOnlyWhenKept()
    {
        using var guard = Start(safeStart: true);

        guard.Arm(TuningKind.CustomMode, isTrial: true);
        Assert.True(File.Exists(MarkerPath));
        Assert.True(guard.IsSkipped(TuningKind.CustomMode));

        guard.EndSkip(TuningKind.CustomMode);
        Assert.False(guard.IsSkipped(TuningKind.CustomMode));
        Assert.True(guard.IsSkipped(TuningKind.GpuOverclock));
    }

    [Fact]
    public void HealthyPeriodClearsMarker()
    {
        using var guard = Start();
        guard.Arm(TuningKind.CustomMode);

        _time.Advance(HealthyPeriod - Second);
        Assert.True(File.Exists(MarkerPath));

        _time.Advance(Second);
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void ArmingAgainRestartsHealthyPeriod()
    {
        using var guard = Start();
        guard.Arm(TuningKind.CustomMode);
        _time.Advance(HealthyPeriod - Second);
        guard.Arm(TuningKind.GpuOverclock);

        _time.Advance(HealthyPeriod - Second);
        Assert.True(File.Exists(MarkerPath));

        _time.Advance(Second);
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void CleanShutdownClearsMarker()
    {
        using (var guard = Start())
        {
            guard.Arm(TuningKind.CustomMode);
            guard.ClearAll();
        }

        Assert.False(Start().FoundMarker);
    }

    [Fact]
    public void UndoingOneKindKeepsMarkerWhileOtherIsPending()
    {
        using var guard = Start();
        guard.Arm(TuningKind.CustomMode);
        guard.Arm(TuningKind.GpuOverclock);

        guard.Clear(TuningKind.CustomMode);
        Assert.True(File.Exists(MarkerPath));

        guard.Clear(TuningKind.GpuOverclock);
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public void SkipLastsOneHealthyRun()
    {
        using (var crashed = Start())
            crashed.Arm(TuningKind.CustomMode);

        using (var skipped = Start())
        {
            _time.Advance(HealthyPeriod);
            Assert.True(skipped.IsSkipped(TuningKind.CustomMode));
        }

        Assert.False(Start().IsSkipped(TuningKind.CustomMode));
    }

    [Fact]
    public void SkippedRunThatDiesEarlyKeepsMarker()
    {
        using (var crashed = Start())
            crashed.Arm(TuningKind.CustomMode);

        using (var skipped = Start())
        {
            skipped.Clear(TuningKind.CustomMode);
            _time.Advance(HealthyPeriod - Second);
        }

        Assert.True(Start().FoundMarker);
    }

    [Fact]
    public void ManualApplyEndsSkipForThatKindOnly()
    {
        var guard = Start(safeStart: true);

        guard.Arm(TuningKind.CustomMode);

        Assert.False(guard.IsSkipped(TuningKind.CustomMode));
        Assert.True(guard.IsSkipped(TuningKind.GpuOverclock));
    }

    [Fact]
    public void SafeStartSkipsWithoutLeavingMarker()
    {
        using (var guard = Start(safeStart: true))
        {
            Assert.False(guard.FoundMarker);
            Assert.True(guard.IsSkipped(TuningKind.CustomMode));
            Assert.True(guard.IsSkipped(TuningKind.GpuOverclock));
        }

        Assert.False(Start().IsSkipped(TuningKind.CustomMode));
    }

    [Fact]
    public void MarkerWriteFailureIsReportedNotThrown()
    {
        Directory.CreateDirectory(MarkerPath);
        var errors = new List<Exception>();
        using var guard = new TuningCrashGuard(MarkerPath, HealthyPeriod, timeProvider: _time, onError: errors.Add);

        guard.Arm(TuningKind.CustomMode);

        Assert.Single(errors);
    }
}
