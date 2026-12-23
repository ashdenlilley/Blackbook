using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.Tuning;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class OverclockDiscreteGPUSettingsWindow
{

    private readonly GPUOverclockController _gpuOverclockController = IoCContainer.Resolve<GPUOverclockController>();

    public OverclockDiscreteGPUSettingsWindow()
    {
        InitializeComponent();

        var (enabled, info) = _gpuOverclockController.GetState();

        _applyCloseGrid.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _saveGrid.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        _contentGrid.IsEnabled = false;

        Loaded += async (_, _) => await PopulateAsync(info);
    }

    private async Task PopulateAsync(GPUOverclockInfo info)
    {
        var ((minCoreDeltaMhz, maxCoreDeltaMhz), (minMemoryDeltaMhz, maxMemoryDeltaMhz), (minVoltageMv, maxVoltageMv)) =
            await Task.Run(_gpuOverclockController.GetRanges);

        _coreSlider.Minimum = minCoreDeltaMhz;
        _coreSlider.Maximum = maxCoreDeltaMhz;
        _coreSlider.Value = Math.Clamp(info.CoreDeltaMhz, minCoreDeltaMhz, maxCoreDeltaMhz);

        _memorySlider.Minimum = minMemoryDeltaMhz;
        _memorySlider.Maximum = maxMemoryDeltaMhz;
        _memorySlider.Value = Math.Clamp(info.MemoryDeltaMhz, minMemoryDeltaMhz, maxMemoryDeltaMhz);

        _voltageCapSlider.Minimum = minVoltageMv - _voltageCapSlider.TickFrequency;
        _voltageCapSlider.Maximum = maxVoltageMv;
        _voltageCapSlider.Value = info.VoltageCapMv >= minVoltageMv
            ? Math.Min(info.VoltageCapMv, maxVoltageMv)
            : _voltageCapSlider.Minimum;

        _voltageLockSlider.Minimum = minVoltageMv - _voltageLockSlider.TickFrequency;
        _voltageLockSlider.Maximum = maxVoltageMv;
        _voltageLockSlider.Value = info.VoltageLockMv >= minVoltageMv
            ? Math.Min(info.VoltageLockMv, maxVoltageMv)
            : _voltageLockSlider.Minimum;

        _coreLabel.Content = $"{(int)_coreSlider.Value:+0;-0;0} {Resource.MHz}";
        _memoryLabel.Content = $"{(int)_memorySlider.Value:+0;-0;0} {Resource.MHz}";
        _voltageCapLabel.Content = _voltageCapSlider.Value <= _voltageCapSlider.Minimum ? Resource.Off : $"{(int)_voltageCapSlider.Value} {Resource.mV}";
        _voltageLockLabel.Content = _voltageLockSlider.Value <= _voltageLockSlider.Minimum ? Resource.Off : $"{(int)_voltageLockSlider.Value} {Resource.mV}";

        _contentGrid.IsEnabled = true;
    }

    private void CoreSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_coreLabel != null && _coreSlider != null)
            _coreLabel.Content = $"{(int)_coreSlider.Value:+0;-0;0} {Resource.MHz}";
    }

    private void MemorySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_memoryLabel != null && _memorySlider != null)
            _memoryLabel.Content = $"{(int)_memorySlider.Value:+0;-0;0} {Resource.MHz}";
    }

    private void VoltageCapSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_voltageCapLabel == null || _voltageCapSlider == null) return;

        if (_voltageCapSlider.Value <= _voltageCapSlider.Minimum)
        {
            _voltageCapLabel.Content = Resource.Off;
        }
        else
        {
            _voltageCapLabel.Content = $"{(int)_voltageCapSlider.Value} {Resource.mV}";
            if (_voltageLockSlider != null && _voltageLockSlider.Value > _voltageLockSlider.Minimum)
            {
                _voltageLockSlider.Value = _voltageLockSlider.Minimum;
            }
        }
    }

    private void VoltageLockSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_voltageLockLabel == null || _voltageLockSlider == null) return;

        if (_voltageLockSlider.Value <= _voltageLockSlider.Minimum)
        {
            _voltageLockLabel.Content = Resource.Off;
        }
        else
        {
            _voltageLockLabel.Content = $"{(int)_voltageLockSlider.Value} {Resource.mV}";
            if (_voltageCapSlider != null && _voltageCapSlider.Value > _voltageCapSlider.Minimum)
            {
                _voltageCapSlider.Value = _voltageCapSlider.Minimum;
            }
        }
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e) => await ApplyAsync(closeWhenKept: false);

    private async void ApplyAndCloseButton_Click(object sender, RoutedEventArgs e) => await ApplyAsync(closeWhenKept: true);

    public static void ShowApplyResult(TuningTrialResult result)
    {
        var (message, type) = result switch
        {
            TuningTrialResult.Kept => (Resource.Snackbar_SettingsApplied_Message, SnackbarType.Success),
            TuningTrialResult.Undone => (Resource.KeepTuningWindow_Undone_Message, SnackbarType.Info),
            TuningTrialResult.UndoFailed => (Resource.KeepTuningWindow_UndoFailed_Message, SnackbarType.Error),
            _ => (Resource.KeepTuningWindow_NotApplied_Message, SnackbarType.Warning)
        };

        SnackbarHelper.Show(Resource.OverclockDiscreteGPUSettingsWindow_Title, message, type);
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var info = GetInfo();

        // An automation can switch the overclock on while this window is open.
        if (!await _gpuOverclockController.SaveWhileOffAsync(info))
        {
            await ApplyAsync(closeWhenKept: true);
            return;
        }

        var message = _gpuOverclockController.IsKept(info)
            ? Resource.OverclockDiscreteGPUSettingsWindow_Saved_Message
            : Resource.OverclockDiscreteGPUSettingsWindow_SavedNotKept_Message;
        SnackbarHelper.Show(Resource.OverclockDiscreteGPUSettingsWindow_Title, message, SnackbarType.Success);
        Close();
    }

    private GPUOverclockInfo GetInfo()
    {
        int voltageLock = _voltageLockSlider.Value <= _voltageLockSlider.Minimum ? 0 : (int)_voltageLockSlider.Value;
        int voltageCap = _voltageCapSlider.Value <= _voltageCapSlider.Minimum ? 0 : (int)_voltageCapSlider.Value;
        return new GPUOverclockInfo((int)_coreSlider.Value, (int)_memorySlider.Value, voltageLock, voltageCap);
    }

    private async Task ApplyAsync(bool closeWhenKept)
    {
        _contentGrid.IsEnabled = false;

        try
        {
            var info = GetInfo();
            var result = await Task.Run(() => _gpuOverclockController.TryStateAsync(info, t => KeepTuningWindow.Show(this, t)));
            ShowApplyResult(result);

            if (closeWhenKept && result == TuningTrialResult.Kept)
                Close();
            else if (result is TuningTrialResult.Undone or TuningTrialResult.UndoFailed)
                await PopulateAsync(_gpuOverclockController.GetState().Item2);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Couldn't apply overclock.", ex);
            SnackbarHelper.Show(Resource.OverclockDiscreteGPUSettingsWindow_Title, ex.Message, SnackbarType.Error);
        }
        finally
        {
            _contentGrid.IsEnabled = true;
        }
    }
}
