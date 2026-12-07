using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Resources;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.Lib.SoftwareDisabler;
using LenovoLegionToolkit.Tuning;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using static LenovoLegionToolkit.Lib.Settings.GodModeSettings;

namespace LenovoLegionToolkit.Lib.Features;

public class PowerModeUnavailableWithoutACException(PowerModeState powerMode) : Exception
{
    public PowerModeState PowerMode { get; } = powerMode;
}

public class PowerModeFeature(
    GodModeController godModeController,
    WindowsPowerModeController windowsPowerModeController,
    WindowsPowerPlanController windowsPowerPlanController,
    ThermalModeListener thermalModeListener,
    PowerModeListener powerModeListener,
    TuningGuard tuningGuard)
    : AbstractWmiFeature<PowerModeState>(WMI.LenovoGameZoneData.GetSmartFanModeAsync, WMI.LenovoGameZoneData.SetSmartFanModeAsync, WMI.LenovoGameZoneData.IsSupportSmartFanAsync, 1)
{
    public bool AllowAllPowerModesOnBattery { get; set; }
    public PowerModeState? LastPowerModeState { get; set; }

    private volatile bool _isTrialFromOtherMode;

    public override async Task<PowerModeState[]> GetAllStatesAsync()
    {
        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);

        var states = new List<PowerModeState>
        {
            PowerModeState.Quiet,
            PowerModeState.Balance,
            PowerModeState.Performance
        };

        if (mi.Properties.SupportsExtremeMode)
        {
            states.Add(PowerModeState.Extreme);
        }

        if (mi.Properties.SupportsGodMode)
        {
            states.Add(PowerModeState.GodMode);
        }

        return states.ToArray();
    }

    public override Task SetStateAsync(PowerModeState state) => SetStateAsync(state, applyGodModePreset: true);

    public async Task SetStateAsync(PowerModeState state, bool applyGodModePreset)
    {
        var allStates = await GetAllStatesAsync().ConfigureAwait(false);
        if (!allStates.Contains(state))
            throw new InvalidOperationException($"Unsupported power mode {state}");

        if (state is PowerModeState.Performance or PowerModeState.GodMode or PowerModeState.Extreme
            && !AllowAllPowerModesOnBattery
            && await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) is PowerAdapterStatus.Disconnected)
            throw new PowerModeUnavailableWithoutACException(state);

        var currentState = await GetStateAsync().ConfigureAwait(false);

        Log.Instance.Trace($"Switching power mode: {currentState} -> {state}");

        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);

        if (mi.Properties.HasQuietToPerformanceModeSwitchingBug && currentState == PowerModeState.Quiet && state == PowerModeState.Performance)
        {
            Log.Instance.Trace($"Workaround: Quiet->Performance bug, routing via Balance");
            thermalModeListener.SuppressNext();
            await base.SetStateAsync(PowerModeState.Balance).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }

        if (mi.Properties.HasGodModeToOtherModeSwitchingBug && currentState == PowerModeState.GodMode && state != PowerModeState.GodMode)
        {
            Log.Instance.Trace($"Workaround: GodMode->other bug, routing via {state} intermediate");
            thermalModeListener.SuppressNext();

            switch (state)
            {
                case PowerModeState.Quiet:
                    await base.SetStateAsync(PowerModeState.Performance).ConfigureAwait(false);
                    break;
                case PowerModeState.Balance:
                    await base.SetStateAsync(PowerModeState.Quiet).ConfigureAwait(false);
                    break;
                case PowerModeState.Performance:
                    await base.SetStateAsync(PowerModeState.Balance).ConfigureAwait(false);
                    break;
                case PowerModeState.Extreme:
                    await base.SetStateAsync(PowerModeState.Extreme).ConfigureAwait(false);
                    break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }

        var sw = Stopwatch.StartNew();
        thermalModeListener.SuppressNext();
        Log.Instance.Trace($"Calling SetSmartFanModeAsync({(int)(object)state + 1})...");
        await powerModeListener.ChangeAsync(state, () => base.SetStateAsync(state), applyGodModePreset).ConfigureAwait(false);
        Log.Instance.Trace($"Power mode change completed [elapsed={sw.ElapsedMilliseconds}ms]");

        var thermalMode = await WMI.LenovoGameZoneData.GetThermalModeAsync().ConfigureAwait(false);
        Log.Instance.Trace($"Thermal Mode after switch: {(ThermalModeState)thermalMode} [expected={state}]");
    }

    /// <summary>Applies a Custom mode state and saves it only if the user keeps it. Values that are already saved are not asked about.</summary>
    public async Task<(TuningTrialResult Result, GodModeApplyResult Applied, SoftwareStatuses Software)> TryGodModeStateAsync(GodModeState state, Action<TuningTrial> ask)
    {
        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        var isNonGaming = mi.Properties.GodModePlatform == GodModePlatform.NonGaming;
        var previousMode = isNonGaming ? PowerModeState.GodMode : await GetStateAsync().ConfigureAwait(false);
        var applyResult = GodModeApplyResult.SoftwareConflict;
        SoftwareStatuses software = null!;

        if (godModeController.HasSavedValues(state) && !tuningGuard.IsSkipped(TuningKind.CustomMode))
        {
            await godModeController.SetStateAsync(state).ConfigureAwait(false);
            var applied = await ApplyAsync(null).ConfigureAwait(false);
            return (applied ? TuningTrialResult.Kept : TuningTrialResult.NotApplied, applyResult, software);
        }

        try
        {
            var result = await tuningGuard.RunTrialAsync(TuningKind.CustomMode,
                () =>
                {
                    _isTrialFromOtherMode = previousMode != PowerModeState.GodMode;
                    return ApplyAsync(state);
                },
                ask,
                () => godModeController.KeepTrialStateAsync(state),
                UndoAsync).ConfigureAwait(false);
            return (result, applyResult, software);
        }
        finally
        {
            _isTrialFromOtherMode = false;
        }

        async Task<bool> ApplyAsync(GodModeState? trialState)
        {
            if (previousMode != PowerModeState.GodMode)
                await SetStateAsync(PowerModeState.GodMode, applyGodModePreset: false).ConfigureAwait(false);

            (applyResult, software) = await godModeController.ApplyStateWithResultAsync(trialState).ConfigureAwait(false);
            var applied = applyResult != GodModeApplyResult.SoftwareConflict;

            if (!applied && previousMode != PowerModeState.GodMode)
                await SetStateAsync(previousMode).ConfigureAwait(false);

            return applied;
        }

        async Task<bool> UndoAsync()
        {
            try
            {
                // The new values are already gone when Custom mode was left in the meantime.
                if (!isNonGaming && await GetStateAsync().ConfigureAwait(false) != PowerModeState.GodMode)
                    return true;

                if (previousMode != PowerModeState.GodMode)
                {
                    await SetStateAsync(previousMode).ConfigureAwait(false);
                    return true;
                }

                // Skipped values were not active before the trial, so undoing it must not apply them.
                if (godModeController.HasSavedPreset() && !tuningGuard.IsSkipped(TuningKind.CustomMode)
                    && (await godModeController.ApplyStateWithResultAsync().ConfigureAwait(false)).Result == GodModeApplyResult.Applied)
                    return true;
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Failed to undo Custom mode settings.", ex);
            }

            godModeController.FallBackToBalance(Resource.Tuning_CustomModeUndoFailed);
            return false;
        }
    }

    public async Task SuspendMode(PowerModeState state)
    {
        TuningTrialResult? trialResult = null;

        // The undo goes back to the mode before the trial, so it replaces the switch below instead of adding one.
        if (_isTrialFromOtherMode)
        {
            trialResult = await tuningGuard.EndTrialAsync().ConfigureAwait(false);
            if (await GetStateAsync().ConfigureAwait(false) != PowerModeState.GodMode)
                return;
        }

        // Custom mode must not come back on resume when it was only on for a trial that could not be undone.
        LastPowerModeState = trialResult is null or TuningTrialResult.Kept
            ? await GetStateAsync().ConfigureAwait(false)
            : null;

        await SetStateAsync(state).ConfigureAwait(false);
    }

    public async Task EnsureCorrectWindowsPowerSettingsAreSetAsync(GodModeSettingsStore.Preset? preset = null, bool skipThrottle = false, SoftwareStatus? vantageStatus = null)
    {
        var machineInfo = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        if (machineInfo.Properties.GodModePlatform == GodModePlatform.NonGaming)
        {
            var itsMode = await IoCContainer.Resolve<ITSModeFeature>().GetStateAsync().ConfigureAwait(false);
            await windowsPowerModeController.SetPowerModeAsync(itsMode, skipThrottle, preset).ConfigureAwait(false);
            await windowsPowerPlanController.SetPowerPlanAsync(itsMode, true, skipThrottle, preset, vantageStatus).ConfigureAwait(false);
            return;
        }

        var state = await GetStateAsync().ConfigureAwait(false);
        await windowsPowerModeController.SetPowerModeAsync(state, preset, skipThrottle).ConfigureAwait(false);
        await windowsPowerPlanController.SetPowerPlanAsync(state, true, preset, skipThrottle, vantageStatus).ConfigureAwait(false);
    }

    public async Task EnsureGodModeStateIsAppliedAsync(bool skipThrottle = false)
    {
        var state = await GetStateAsync().ConfigureAwait(false);
        var skipGodMode = tuningGuard.IsSkipped(TuningKind.CustomMode) || !godModeController.HasSavedPreset();
        if (state != PowerModeState.GodMode || skipGodMode)
        {
            Log.Instance.Trace($"God Mode preset not applied. [state={state}, skipGodMode={skipGodMode}]");
            await EnsureCorrectWindowsPowerSettingsAreSetAsync(skipThrottle: skipThrottle).ConfigureAwait(false);
            return;
        }

        await godModeController.ApplyStateAsync().ConfigureAwait(false);
    }
}
