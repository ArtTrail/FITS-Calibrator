using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>Tools → Settings.</summary>
public partial class SettingsViewModel : ViewModelBase
{
    private readonly AppConfig _cfg = ConfigService.Current;

    [ObservableProperty] private bool _checkForUpdatesAtStartup;

    public string ConfigFolder => ConfigService.AppDataDir;
    public string LogFolder => SessionLogService.LogDir;

    public Action? CloseCallback { get; set; }
    public Action<string>? OpenFolderAction { get; set; }

    public SettingsViewModel()
    {
        _checkForUpdatesAtStartup = _cfg.CheckForUpdatesAtStartup;
    }

    [RelayCommand]
    private void Save()
    {
        _cfg.CheckForUpdatesAtStartup = CheckForUpdatesAtStartup;
        ConfigService.Save();
        SessionLogService.Write($"[Settings] Check for updates at startup: {(CheckForUpdatesAtStartup ? "on" : "off")}");
        CloseCallback?.Invoke();
    }

    [RelayCommand] private void Cancel() => CloseCallback?.Invoke();
    [RelayCommand] private void OpenConfigFolder() => OpenFolderAction?.Invoke(ConfigFolder);
}
