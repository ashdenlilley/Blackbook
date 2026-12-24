using System;
using System.Windows;
using System.Windows.Threading;
using LenovoLegionToolkit.Tuning;
using LenovoLegionToolkit.WPF.Resources;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class KeepTuningWindow
{
    private readonly TuningTrial _trial;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private KeepTuningWindow(TuningTrial trial)
    {
        _trial = trial;

        InitializeComponent();
        Refresh();

        _timer.Tick += (_, _) => Refresh();
        _timer.Start();

        Loaded += async (_, _) =>
        {
            await _trial.Answered;
            Close();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _trial.Undo();
        };
    }

    /// <summary>Can be called from any thread and does not wait. If the window cannot open, the countdown still ends in an undo.</summary>
    public static void Show(Window owner, TuningTrial trial) => owner.Dispatcher.InvokeAsync(() =>
    {
        if (!trial.Answered.IsCompleted)
            new KeepTuningWindow(trial) { Owner = owner }.ShowDialog();
    });

    private void Refresh()
    {
        var remaining = _trial.Remaining;
        _messageTextBlock.Text = string.Format(Resource.KeepTuningWindow_Message, Math.Ceiling(remaining.TotalSeconds));

        if (remaining == TimeSpan.Zero)
            _trial.Undo();
    }

    private void KeepButton_Click(object sender, RoutedEventArgs e) => _trial.Keep();

    private void UndoButton_Click(object sender, RoutedEventArgs e) => _trial.Undo();
}
