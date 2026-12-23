using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace LenovoLegionToolkit.Linux.App;

public sealed class App(Func<MainViewModel> model) : Application
{
    public App() : this(() => new MainViewModel(new Backend())) { }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(model());
        base.OnFrameworkInitializationCompleted();
    }
}
