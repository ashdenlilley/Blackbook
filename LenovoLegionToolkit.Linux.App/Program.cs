using System;
using Avalonia;

namespace LenovoLegionToolkit.Linux.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseX11()
        .UseSkia()
        .UseHarfBuzz()
        .With(new X11PlatformOptions { WmClass = "blackbook-app" })
        .LogToTrace();
}
