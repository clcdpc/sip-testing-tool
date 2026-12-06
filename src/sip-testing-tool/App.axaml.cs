using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Controls;
using Avalonia.Input;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.ViewModels;
using Clc.Sip.Desktop.Views;

namespace Clc.Sip.Desktop;

public partial class App : Application
{
    private readonly UpdateService? updates;
    private readonly SettingsStore? settings;

    public App() { }

    internal App(UpdateService updates, SettingsStore? settings = null)
    {
        this.updates = updates;
        this.settings = settings;
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        InputElement.GotFocusEvent.AddClassHandler<TextBox>((field, args) =>
        {
            if (args.NavigationMethod == NavigationMethod.Tab) { field.SelectAll(); }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var model = new MainWindowViewModel(settingsStore: settings, updates: updates);
            model.RestartRequested += () => desktop.Shutdown();
            desktop.MainWindow = new MainWindow { DataContext = model };
            desktop.MainWindow.Opened += async (_, _) => await model.InitializeAsync();
            desktop.Exit += (_, _) => model.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
