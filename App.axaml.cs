using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FitsCalibrator.Services;
using FitsCalibrator.ViewModels;

namespace FitsCalibrator;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            SessionLogService.Initialize($"v{AppVersion.Version}");
            UiActivityLogger.Start();

            var mainWindow = new MainWindow();
            var vm         = new MainWindowViewModel();
            mainWindow.DataContext = vm;
            vm.BrowseUpdateFolderFunc = mainWindow.BrowseUpdateFolderAsync;
            vm.ShowInfoFunc           = mainWindow.ShowInfoAsync;
            vm.OpenUrlAction          = MainWindow.OpenUrl;
            vm.RequestAppExitAction   = () => mainWindow.Close();

            desktop.MainWindow = mainWindow;
            _ = vm.Processing.ApplyOrbitSettings();     // answers other apps if the user allows it
        }

        base.OnFrameworkInitializationCompleted();
    }
}
