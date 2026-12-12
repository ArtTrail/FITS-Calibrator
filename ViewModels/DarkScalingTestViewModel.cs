using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Core.Pipeline;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>Tools → Test Dark Scaling (#15): scales a longer master dark down to a shorter one's
/// exposure and shows how close it comes, region by region, before scaled darks are used.</summary>
public partial class DarkScalingTestViewModel : ViewModelBase
{
    private static string _lastBias = "", _lastLong = "", _lastShort = "";

    public Func<string, string?, bool, Task<string?>>? PickFileFunc { get; set; }
    public Action? CloseCallback { get; set; }

    [ObservableProperty] private string _biasPath = _lastBias;
    [ObservableProperty] private string _longDarkPath = _lastLong;
    [ObservableProperty] private string _shortDarkPath = _lastShort;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private IBrush _summaryBrush = ProcessingViewModel.BrushFg;
    public ObservableCollection<string> Warnings { get; } = new();
    public ObservableCollection<DarkScalingTest.Row> Rows { get; } = new();
    [ObservableProperty] private string _scaleText = "";
    [ObservableProperty] private bool _hasRows;

    private async Task<string?> Pick(string title, string current)
    {
        if (PickFileFunc is null) return null;
        var d = current.Trim().Length > 0 ? Path.GetDirectoryName(current.Trim()) : null;
        return await PickFileFunc(title, d is not null && Directory.Exists(d) ? d : null, true);
    }

    [RelayCommand] private async Task BrowseBias() { var f = await Pick("Choose the master bias", BiasPath); if (f is not null) BiasPath = f; }
    [RelayCommand] private async Task BrowseLong() { var f = await Pick("Choose the longer master dark (the one to scale)", LongDarkPath); if (f is not null) LongDarkPath = f; }
    [RelayCommand] private async Task BrowseShort() { var f = await Pick("Choose the shorter master dark (the real one to compare with)", ShortDarkPath); if (f is not null) ShortDarkPath = f; }
    [RelayCommand] private void Close() => CloseCallback?.Invoke();

    [RelayCommand]
    private async Task Run()
    {
        if (IsRunning) return;
        Rows.Clear(); Warnings.Clear(); ScaleText = ""; HasRows = false;
        string b = BiasPath.Trim(), l = LongDarkPath.Trim(), s = ShortDarkPath.Trim();
        if (!File.Exists(b) || !File.Exists(l) || !File.Exists(s))
        {
            Summary = "Choose all three files: a master bias, a longer master dark and a shorter master dark.";
            SummaryBrush = ProcessingViewModel.BrushErr;
            SessionLogService.Write($"[DarkScalingTest] Not run, a file is missing: bias \"{b}\", longer \"{l}\", shorter \"{s}\"");
            return;
        }
        _lastBias = b; _lastLong = l; _lastShort = s;
        IsRunning = true;
        Summary = "Measuring …"; SummaryBrush = ProcessingViewModel.BrushAccent;
        try
        {
            var r = await Task.Run(() => DarkScalingTest.Run(b, l, s));
            foreach (var p in r.Problems) Warnings.Add("⚠  " + p);
            if (r.ScalesUp)
                Warnings.Add("⚠  The \"longer\" dark is shorter than the one it is compared with: this scales a dark UP, which FITS Calibrator never does when calibrating. Swap the two darks.");
            foreach (var row in r.Rows) Rows.Add(row);
            HasRows = Rows.Count > 0;
            ScaleText = $"{r.From.Name} ({FrameInfo.Secs(r.From.Exposure)}) scaled to {FrameInfo.Secs(r.To.Exposure)} using {r.Bias.Name}: scale × {r.Scale:0.#####}";
            double worstScaled = 0, worstPlain = 0;
            foreach (var row in r.Rows)
            {
                worstScaled = Math.Max(worstScaled, Math.Abs(row.ScaledError));
                worstPlain = Math.Max(worstPlain, Math.Abs(row.UnscaledError));
            }
            Summary = $"Largest error: scaled {worstScaled:0.00} ADU, unscaled {worstPlain:0.00} ADU.";
            SummaryBrush = worstScaled < 1 && r.Problems.Count == 0 && !r.ScalesUp ? ProcessingViewModel.BrushOk : ProcessingViewModel.BrushWarn;
            ActivityLogService.Instance.Log(LogLevel.Info, $"Test Dark Scaling: {ScaleText}. {Summary}");
            // Everything the window shows, in the diagnostics log.
            SessionLogService.Write("[DarkScalingTest] Bias        : " + b);
            SessionLogService.Write("[DarkScalingTest] Longer dark : " + l);
            SessionLogService.Write("[DarkScalingTest] Shorter dark: " + s);
            SessionLogService.Write($"[DarkScalingTest] {ScaleText}");
            SessionLogService.Write($"[DarkScalingTest] {"Region",-20}{"Scaled err",12}{"Unscaled err",14}{"Dark signal",13}  (ADU, sigma-clipped means)");
            foreach (var row in r.Rows)
                SessionLogService.Write($"[DarkScalingTest] {row.Region,-20}{row.ScaledError,12:0.00}{row.UnscaledError,14:0.00}{row.DarkSignal,13:0.00}");
            foreach (var w in Warnings)
                SessionLogService.Write("[DarkScalingTest] WARNING " + w.TrimStart('⚠', ' '));
            SessionLogService.Write($"[DarkScalingTest] {Summary} Verdict: {(r.Problems.Count > 0 || r.ScalesUp ? "see the warnings above" : worstScaled < 1 ? "scaling works (scaled error under 1 ADU everywhere)" : "scaled error is 1 ADU or more in at least one region")}");
        }
        catch (Exception ex)
        {
            Summary = "Could not run the test: " + ex.Message;
            SummaryBrush = ProcessingViewModel.BrushErr;
            SessionLogService.Write($"[DarkScalingTest] FAILED (bias {b}, longer {l}, shorter {s}): {ex}");
        }
        finally { IsRunning = false; }
    }
}
