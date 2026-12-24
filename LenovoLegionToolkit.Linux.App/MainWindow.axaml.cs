using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace LenovoLegionToolkit.Linux.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel? _model;

    /// <summary>For the XAML loader only.</summary>
    public MainWindow() => InitializeComponent();

    public MainWindow(MainViewModel model) : this()
    {
        DataContext = _model = model;
        model.PropertyChanged += OnModelChanged;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _model?.Resume();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
            _model?.Close();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty)
            return;
        if (WindowState == WindowState.Minimized)
            _model?.Pause();
        else if (IsVisible)
            _model?.Resume();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.IsAsking) || _model is not { IsAsking: true })
            return;

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        // Undo, so that a stray key press does the safe thing.
        Dispatcher.UIThread.Post(() => UndoButton.Focus(), DispatcherPriority.Loaded);
    }
}
