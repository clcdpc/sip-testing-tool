using System.Text;
using Avalonia;

namespace Clc.Sip.Desktop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => BuildAvaloniaApp(static () => new App());

    internal static AppBuilder BuildAvaloniaApp(Func<App> createApp)
        => AppBuilder.Configure(createApp).UsePlatformDetect().WithInterFont().LogToTrace();
}
