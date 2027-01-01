using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>One row of the Run tab's Batch: a folder of lights to watch (or process once) and
/// where its Calibrated folder goes. The masters, plate solving and every other setting come from
/// the Data and Plate Solve tabs and are shared by all rows.</summary>
public partial class NightPlanRowViewModel : ObservableObject
{
    private readonly ProcessingViewModel _owner;

    public NightPlanRowViewModel(ProcessingViewModel owner, NightPlanRow? saved = null)
    {
        _owner = owner;
        if (saved is null) return;
        _enabled = saved.Enabled;
        _name = saved.Name ?? "";
        _inputDir = saved.InputDir ?? "";
        _outputDir = saved.OutputDir ?? "";
    }

    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(DisplayName))] private string _name = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(DisplayName), nameof(GuessedName))] private string _inputDir = "";
    [ObservableProperty] private string _outputDir = "";
    /// <summary>What this row is doing in the current run (blank when idle).</summary>
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private IBrush _statusBrush = ProcessingViewModel.BrushHint;
    /// <summary>False while a run is going: the folders can't change under it.</summary>
    [ObservableProperty] private bool _editable = true;

    // Counters of the current run, for the status line and the Run tab's totals.
    internal int CalDone, CalFailed, CalTotal, PsDone, PsFailed, PsTotal, Skipped;

    /// <summary>The name used in the log: the Name box, or one guessed from the input folder.</summary>
    public string DisplayName => Name.Trim().Length > 0 ? Name.Trim() : GuessedName;

    /// <summary>The target's name from a capture-program path such as
    /// W:\NINA Acquisitions\NGC 7790\2026-12-11\LIGHT → "NGC 7790": the nearest folder that isn't a
    /// date or a frame-type folder.</summary>
    public string GuessedName => GuessName(InputDir);

    public static string GuessName(string? path)
    {
        var p = (path ?? "").Trim().TrimEnd('\\', '/');
        if (p.Length == 0) return "Folder";
        var parts = p.Split('\\', '/').Where(s => s.Length > 0).ToArray();
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            var s = parts[i];
            if (Regex.IsMatch(s, @"^(LIGHTS?|FLATS?|DARKS?|BIAS|SNAPSHOT)$", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(s, @"^\d{4}[-_.]?\d{2}[-_.]?\d{2}$")) continue;     // 2026-12-11, 20261211
            if (Regex.IsMatch(s, @"^\d{1,2}[-_.]\d{1,2}[-_.]\d{4}$")) continue;     // 12_11_2026
            if (s.EndsWith(':')) break;                                              // drive letter
            return s;
        }
        return parts.Length > 0 ? parts[^1] : "Folder";
    }

    /// <summary>The counters as one line: "12 calibrated · 12 solved", with failures.</summary>
    internal string CountsText(bool cal, bool ps)
    {
        var bits = new System.Collections.Generic.List<string>();
        if (cal) bits.Add($"{CalDone} calibrated" + (CalFailed > 0 ? $" ({CalFailed} failed)" : ""));
        if (ps) bits.Add($"{PsDone} solved" + (PsFailed > 0 ? $" ({PsFailed} failed)" : ""));
        if (Skipped > 0) bits.Add($"{Skipped} calibration frame{(Skipped == 1 ? "" : "s")} skipped");
        return string.Join(" · ", bits);
    }

    internal void ResetCounts() { CalDone = CalFailed = CalTotal = PsDone = PsFailed = PsTotal = Skipped = 0; }

    internal void SetStatus(string text, IBrush brush) { Status = text; StatusBrush = brush; }

    public NightPlanRow ToConfig() => new() { Enabled = Enabled, Name = Name.Trim(), InputDir = InputDir.Trim(), OutputDir = OutputDir.Trim() };

    [RelayCommand]
    private async Task BrowseInput()
    {
        if (_owner.PickFolderFunc is null) return;
        var d = await _owner.PickFolderFunc("Batch: choose a folder of lights", Directory.Exists(InputDir) ? InputDir : null);
        if (d is null) return;
        var old = InputDir;
        InputDir = d;
        // Like the Data tab: the output follows the input until it is set separately.
        if (string.IsNullOrWhiteSpace(OutputDir) || OutputDir == old) OutputDir = d;
    }

    [RelayCommand]
    private async Task BrowseOutput()
    {
        if (_owner.PickFolderFunc is null) return;
        var d = await _owner.PickFolderFunc("Batch: choose where the Calibrated folder goes", Directory.Exists(OutputDir) ? OutputDir : null);
        if (d is not null) OutputDir = d;
    }

    [RelayCommand] private void Remove() => _owner.RemovePlanRow(this);
    [RelayCommand] private void MoveUp() => _owner.MovePlanRow(this, -1);
    [RelayCommand] private void MoveDown() => _owner.MovePlanRow(this, +1);
}
