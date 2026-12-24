using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using LenovoLegionToolkit.Linux.App;
using Xunit;
using Page = LenovoLegionToolkit.Linux.App.Page;

namespace LenovoLegionToolkit.Linux.Tests;

/// <summary>The window without a display. Its commands are real processes that change the fake laptop.</summary>
public class WindowTests
{
    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(WindowTests));

    public static AppBuilder BuildAvaloniaApp() => AppBuilder
        .Configure(() => new App.App(() => throw new NotSupportedException()))
        .UseHeadless(new());

    [Fact]
    public void RunsTheInstalledToolWithoutAShell()
    {
        var info = Elevated.Change(["limits", "a=1; rm -rf /", "$(id)"]);

        Assert.Equal("pkexec", info.FileName);
        Assert.Equal(["/opt/blackbook/blackbook", "limits", "a=1; rm -rf /", "$(id)"], info.ArgumentList);
        Assert.False(info.UseShellExecute);
        Assert.Equal("/opt/blackbook/blackbook", Elevated.Read(["status", "--json"]).FileName);
    }

    [Fact]
    public async Task KeepsATrial()
    {
        using var laptop = Demo.Laptop();
        var run = new FakeBackend(laptop).Change(["gpu", "core=100"], isTrial: true);

        run.Keep(); // Before the values are active this must do nothing.
        Assert.True(await run.Applied);
        Assert.Equal("core=100", laptop.Read("gpu"));
        run.Keep();
        var result = await run.Finished;

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Kept", result.Output);
        Assert.Equal("core=100", laptop.Read("gpu"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoesATrial(bool whenApplied)
    {
        using var laptop = Demo.Laptop();
        var run = new FakeBackend(laptop).Change(["gpu", "core=100"], isTrial: true);

        if (whenApplied)
            Assert.True(await run.Applied);
        run.Undo();
        run.Keep();

        Assert.Contains("Undone", (await run.Finished).Output);
        Assert.Equal("core=0", laptop.Read("gpu"));
    }

    [Fact]
    public async Task ReportsATrialThatWasRefused()
    {
        using var laptop = Demo.Laptop();
        var run = new FakeBackend(laptop).Change(["gpu", "core=9999"], isTrial: true);

        Assert.False(await run.Applied);
        var result = await run.Finished;

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("outside the range", result.Output);
    }

    [Fact]
    public async Task ReportsAProgramThatDoesNotStart()
    {
        var run = CommandRun.Start(new ProcessStartInfo("/nonexistent/pkexec") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true }, isTrial: true);

        Assert.False(await run.Applied);
        Assert.Null((await run.Finished).ExitCode);
    }

    [Fact]
    public Task ShowsOnlyWhatWasReadBack() => InWindow(() => FakeLaptop.Full(), async (window, model, backend) =>
    {
        model.SelectedPage = Page.Power;
        window.UpdateLayout();
        var limit = model.Limits[1];
        var slider = window.GetVisualDescendants().OfType<Slider>().Single(s => s.DataContext == limit);
        // Binding a slider can cut the value to a range that it does not know yet.
        Assert.Equal((50d, 160d, 120d), (slider.Minimum, slider.Maximum, slider.Value));
        Assert.False(model.ApplyLimits.CanExecute(null));

        slider.Value = 140;
        Assert.True(limit.IsEdited);
        Assert.StartsWith("Now 120", limit.State);
        await model.ReadStatusAsync();
        Assert.Equal(140, limit.Wanted);

        model.ApplyLimits.Execute(null);
        Assert.StartsWith("Now 120", limit.State);
        await Idle(model);

        Assert.Equal(["limits ppt_pl2_sppt=140"], backend.Commands);
        Assert.False(limit.IsEdited);
        Assert.StartsWith("Now 140", limit.State);
        Assert.Contains("exit code 0", model.ActivityState);
    });

    [Fact]
    public Task MarksAModeOnlyAfterItWasReadBack() => InWindow(() => FakeLaptop.Full(), async (_, model, backend) =>
    {
        var balanced = model.Modes.Single(m => m.Value == "balanced");
        balanced.Select.Execute(null);
        Assert.False(balanced.IsActive);
        Assert.False(balanced.Select.CanExecute(null));
        await Idle(model);

        Assert.True(balanced.IsActive);
        Assert.False(model.LimitsEnabled);
        Assert.NotNull(model.LimitsHint);

        model.ConservationChoices[0].Select.Execute(null);
        await Idle(model);
        Assert.True(model.ConservationChoices[0].IsActive);
        Assert.Equal(["mode balanced", "conservation on"], backend.Commands);
    });

    [Fact]
    public Task TurnsAutomaticModesOnAndOff() => InWindow(Demo.Laptop, async (window, model, backend) =>
    {
        backend.ChangeMode("balanced");
        model.SelectedPage = Page.Power;
        await Until(() => model.Auto.HasChoices);
        window.UpdateLayout();
        Assert.Equal("Off", model.Auto.State);
        Assert.DoesNotContain(model.Auto.Choices, c => c.Value == "custom");
        Assert.Equal(("low-power", "performance"), (model.Auto.Battery?.Value, model.Auto.Mains?.Value));
        Assert.False(model.TurnOffAuto.CanExecute(null));

        window.GetVisualDescendants().OfType<ComboBox>().Last().SelectedItem = model.Auto.Choices[1];
        await model.ReadStatusAsync();
        Assert.Equal("balanced", model.Auto.Mains?.Value);
        model.TurnOnAuto.Execute(null);
        await Idle(model);

        Assert.Equal("On: Low power on battery, Balanced on mains", model.Auto.State);
        Assert.Contains("power-profiles-daemon", model.Auto.Note);
        Assert.Equal("Low power", model.ModeText);
        Assert.False(model.TurnOnAuto.CanExecute(null));

        model.Auto.Battery = model.Auto.Choices[1];
        Assert.True(model.Auto.IsEdited);
        Assert.StartsWith("On: Low power", model.Auto.State);

        model.TurnOffAuto.Execute(null);
        await Idle(model);
        Assert.Equal("Off", model.Auto.State);
        Assert.Equal(["auto on battery=low-power mains=balanced", "auto off"], backend.Commands);
    });

    [Fact]
    public Task SavesForgetsAndLoadsTuning() => InWindow(Demo.Laptop, async (window, model, backend) =>
    {
        backend.ChangeMode("custom");
        model.SelectedPage = Page.Startup;
        await Until(() => model.Service.State == "Running, and starts with the laptop");
        window.UpdateLayout();
        var limits = model.Service.Items.Single(i => i.Name == "limits");
        Assert.Equal("Nothing saved", limits.Values);
        Assert.False(limits.Forget.CanExecute(null) || model.LoadTuning.CanExecute(null));

        limits.Save.Execute(null);
        await Idle(model);
        Assert.Contains("ppt_pl1_spl=", limits.Values);
        Assert.True(limits.IsSaved);
        model.LoadTuning.Execute(null);
        await Idle(model);
        Assert.Contains("oaded", limits.State);
        limits.Forget.Execute(null);
        await Idle(model);
        Assert.Equal("Nothing saved", limits.Values);
        Assert.Equal(["tuning save limits", "tuning load", "tuning off limits"], backend.Commands);
    });

    [Fact]
    public Task SaysOnTheFirstPageThatTuningWasSkippedOrTheServiceIsOff() => InWindow(Demo.Laptop, async (_, model, backend) =>
    {
        Assert.Equal(Page.Overview, model.SelectedPage);
        await model.ReadStatusAsync();
        Assert.Null(model.Service.Note);

        backend.Laptop.Put(SavedTuning.File, new SavedTuning(null, null, -30).ToText().TrimEnd());
        backend.Laptop.Put(TuningState.SkipFile, "the laptop froze");
        await model.ReadStatusAsync();
        Assert.Contains("sudo blackbook tuning load", model.Service.Note);

        backend.Laptop.Put(ServiceState.Processes, "");
        await model.ReadStatusAsync();
        Assert.StartsWith("The background service is NOT running", model.Service.Note);
        Assert.Contains("NOT running", model.Service.State);
    });

    [Fact]
    public Task AsksBeforeKeepingATrial() => InWindow(Demo.Laptop, async (window, model, backend) =>
    {
        model.SelectedPage = Page.Gpu;
        await Until(() => model.HasGpuSettings);
        Assert.StartsWith("Not known", model.GpuSettings.Single(s => s.Name == "max-clock").State);
        var core = model.GpuSettings[0];
        core.Wanted = 100;
        model.ApplyGpu.Execute(null);
        Assert.False(model.IsAsking);
        await Until(() => model.IsAsking);
        Assert.InRange(model.SecondsLeft, 20, 30);
        await Until(() => core.Current == 100);
        Assert.True(model.IsAsking);

        window.Close();
        await Idle(model);

        Assert.Equal(["gpu core=100"], backend.Commands);
        Assert.Contains("Undone", model.ActivityOutput);
        Assert.Equal("Undone", model.ActivityState);
        Assert.False(model.ActivityFailed);
        Assert.Equal(0, core.Current);
        Assert.Equal(0, core.Wanted);
    });

    [Fact]
    public Task ListsTheProgramsOnTheGpuPage() => InWindow(Demo.Laptop, async (_, model, backend) =>
    {
        model.SelectedPage = Page.Gpu;
        await Until(() => model.GpuUserList.Count == 2);
        Assert.StartsWith("The GPU is awake, and 2 programs have it open.", model.GpuUsersState);
        Assert.Contains("could not be checked", model.GpuUsersNote);
        Assert.Empty(backend.Commands);
    });

    [Fact]
    public Task ChangesTheVrrPolicyAsTheUser() => InWindow(Demo.Laptop, async (_, model, backend) =>
    {
        model.SelectedPage = Page.Power;
        await Until(() => model.Vrr.CanChoose);
        Assert.Contains("240 Hz", model.Vrr.State);
        Assert.Null(model.Vrr.Note);
        Assert.True(model.Vrr.Choices[0].IsActive);

        model.Vrr.Choices[1].Select.Execute(null);
        Assert.DoesNotContain("password", model.ActivityState);
        Assert.False(model.Vrr.Choices[1].IsActive);
        await Idle(model);

        Assert.True(model.Vrr.Choices[1].IsActive);
        Assert.Equal(["as user: vrr automatic"], backend.Commands);
    });

    [Fact]
    public Task SaysWhyVrrIsMissing() => InWindow(() => new(), async (_, model, _) =>
    {
        model.SelectedPage = Page.Power;
        await Until(() => model.Vrr.State != "Reading…");
        Assert.Contains("cannot be read", model.Vrr.State);
        Assert.False(model.Vrr.CanChoose);
    });

    [Fact]
    public Task StopsReadingWhileMinimised() => InWindow(() => FakeLaptop.Full(), async (window, _, backend) =>
    {
        var reads = backend.Reads;
        await Until(() => backend.Reads > reads);

        window.WindowState = WindowState.Minimized;
        await Task.Delay(200);
        reads = backend.Reads;
        await Task.Delay(4000);
        Assert.Equal(reads, backend.Reads);

        window.WindowState = WindowState.Normal;
        await Until(() => backend.Reads > reads);
    });

    [Fact]
    public Task ReadsTheVoltageOnlyOnRequest() => InWindow(Demo.Laptop, async (_, model, backend) =>
    {
        model.SelectedPage = Page.Voltage;
        Assert.Contains("Not read yet", model.VoltageState);
        Assert.Empty(backend.Commands);

        model.ReadVoltage.Execute(null);
        await Idle(model);
        Assert.StartsWith("Now \u221230 mV", model.VoltageState);

        model.Voltage.Wanted = -45;
        Assert.True(model.ApplyVoltage.CanExecute(null));
        model.ApplyVoltage.Execute(null);
        await Until(() => model.IsAsking);
        Assert.False(model.VoltageNotApplied);
        model.Keep.Execute(null);
        await Idle(model);
        Assert.Contains("Kept", model.ActivityOutput);
        Assert.Contains("Changed since", model.VoltageState);
        Assert.Null(model.Voltage.Wanted);

        model.Voltage.Wanted = 0;
        Assert.False(model.ApplyVoltage.CanExecute(null));
    });

    [Fact]
    public Task SaysWhyThingsAreMissing() => InWindow(() => new(), (window, model, _) =>
    {
        Assert.Contains("lenovo-wmi-gamezone", model.ModeReason);
        Assert.Contains("lenovo-wmi-other", model.LimitsReason);
        Assert.Contains("ideapad_laptop", model.ConservationReason);
        Assert.Equal("No battery reported.", model.BatteryReason);
        Assert.False(model.HasBattery || model.HasLimits || model.HasConservation);
        Assert.NotNull(model.FansReason);
        return Task.CompletedTask;
    });

    [Fact]
    public Task EveryPageOpensAndItsControlsHaveNames() => InWindow(Demo.Laptop, async (window, model, _) =>
    {
        foreach (var page in Enum.GetValues<Page>())
        {
            model.SelectedPage = page;
            await Until(() => page != Page.Gpu || model.HasGpuSettings);
            window.UpdateLayout();
            foreach (var control in window.GetVisualDescendants().OfType<Control>().Where(c => c is Slider or NumericUpDown or ComboBox or ProgressBar && c.IsEffectivelyVisible))
                Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(control)), $"{control} on {page}");
        }
    });

    private static Task InWindow(Func<FakeLaptop> create, Func<MainWindow, MainViewModel, FakeBackend, Task> test) => Session.Dispatch(async () =>
    {
        using var laptop = create();
        var backend = new FakeBackend(laptop);
        var model = new MainViewModel(backend);
        var window = new MainWindow(model);
        window.Show();
        await Until(() => model.HasStatus);
        try
        {
            await test(window, model, backend);
        }
        finally
        {
            window.Close();
        }

        return true;
    }, default);

    private static Task Idle(MainViewModel model) => Until(() => !model.IsBusy);

    private static async Task Until(Func<bool> condition)
    {
        for (var waited = Stopwatch.StartNew(); !condition(); await Task.Delay(20))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), "Timed out.");
    }
}
