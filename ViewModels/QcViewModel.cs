using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Core.Calibration;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>Issue #23: the QC (Quality Check) tab. Browse to any master and see whether it is fit to
/// use; optionally compare it with a second master. Read-only: the files are never changed.</summary>
public partial class QcViewModel : ViewModelBase
{
    private readonly AppConfig _cfg = ConfigService.Current;
    private MasterFrame? _frame, _other;
    private QualityCheck.Result? _result;

    public Func<string, string?, bool, Task<string?>>? PickFileFunc { get; set; }

    public static readonly string[] KindChoices = { "Automatic (from the header)", "Bias", "Dark", "Dark-flat", "Flat" };
    public string[] Kinds => KindChoices;

    [ObservableProperty] private string _filePath = "";
    [ObservableProperty] private string _comparePath = "";
    [ObservableProperty] private int _kindIndex;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] private bool _isBusy;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasCompare))] private bool _hasResult;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private IBrush _statusBrush = ProcessingViewModel.BrushHint;
    [ObservableProperty] private Bitmap? _preview;
    [ObservableProperty] private Bitmap? _histogram;
    [ObservableProperty] private string _histoLow = "";
    [ObservableProperty] private string _histoHigh = "";
    [ObservableProperty] private string _previewNote = "";
    [ObservableProperty] private Bitmap? _difference;

    public bool IsIdle => !IsBusy;
    public bool HasCompare => HasResult && CompareLines.Count > 0;

    public ObservableCollection<QualityCheck.HeaderRow> HeaderRows { get; } = new();
    public ObservableCollection<string> StatLines { get; } = new();
    public ObservableCollection<string> Verdicts { get; } = new();
    public ObservableCollection<string> CompareLines { get; } = new();

    public QcViewModel()
    {
        _filePath = _cfg.QcLastFile;
        CompareLines.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasCompare));
    }

    private static string? StartDir(string path)
    {
        try
        {
            path = path.Trim();
            if (File.Exists(path)) return Path.GetDirectoryName(path);
            if (Directory.Exists(path)) return path;
        }
        catch { }
        return null;
    }

    [RelayCommand]
    private async Task Browse()
    {
        if (PickFileFunc is null) return;
        var p = await PickFileFunc("Choose a master to check", StartDir(FilePath), true);
        if (string.IsNullOrEmpty(p)) return;
        FilePath = p;
        await Check();
    }

    [RelayCommand]
    private async Task BrowseCompare()
    {
        if (PickFileFunc is null) return;
        var p = await PickFileFunc("Choose a second master to compare with", StartDir(ComparePath), true);
        if (string.IsNullOrEmpty(p)) return;
        ComparePath = p;
        _other = null;
        await RunCompare();
    }

    [RelayCommand]
    private void ClearCompare()
    {
        ComparePath = "";
        _other = null;
        CompareLines.Clear();
        Difference = null;
    }

    partial void OnKindIndexChanged(int value)
    {
        if (_frame is not null && !IsBusy) _ = Analyse(reload: false);
    }

    /// <summary>Reads the file again (it may have been rebuilt) and analyses it.</summary>
    [RelayCommand]
    private Task Check() => Analyse(reload: true);

    private MasterAnalysis.Kind? ChosenKind => KindIndex switch
    {
        1 => MasterAnalysis.Kind.Bias,
        2 => MasterAnalysis.Kind.Dark,
        3 => MasterAnalysis.Kind.DarkFlat,
        4 => MasterAnalysis.Kind.Flat,
        _ => null,
    };

    private async Task Analyse(bool reload)
    {
        var path = FilePath.Trim().Trim('"');
        if (path.Length == 0) { SetStatus("Choose a master FITS file with Browse.", ProcessingViewModel.BrushHint); return; }
        if (!File.Exists(path)) { SetStatus("✗  File not found: " + path, ProcessingViewModel.BrushErr); return; }
        IsBusy = true;
        SetStatus("Reading and analysing " + Path.GetFileName(path) + " …", ProcessingViewModel.BrushHint);
        var kind = ChosenKind;
        try
        {
            var frame = reload || _frame is null || _frame.Source != path ? null : _frame;
            var r = await Task.Run(() => QualityCheck.Run(frame ?? MasterFrame.Load(path), kind));
            _frame = r.Frame;
            _result = r;
            _cfg.QcLastFile = path;
            Show(r);
            int warn = r.Verdicts.Count(v => v.StartsWith('⚠'));
            SetStatus(warn == 0 ? "✓  Checked " + Path.GetFileName(path) + ": no problems found."
                                : $"⚠  Checked {Path.GetFileName(path)}: {warn} thing{(warn == 1 ? "" : "s")} to look at (below).",
                      warn == 0 ? ProcessingViewModel.BrushOk : ProcessingViewModel.BrushWarn);
            if (reload) _other = null;
            if (ComparePath.Trim().Length > 0) await RunCompare();
        }
        catch (Exception ex)
        {
            _frame = null; _result = null; HasResult = false;
            SetStatus("✗  Can't read this file as a FITS image: " + ex.Message, ProcessingViewModel.BrushErr);
        }
        finally { IsBusy = false; }
    }

    private async Task RunCompare()
    {
        CompareLines.Clear();
        Difference = null;
        if (_frame is null || _result is null) return;
        var path = ComparePath.Trim().Trim('"');
        if (!File.Exists(path)) { CompareLines.Add("✗  File not found: " + path); return; }
        IsBusy = true;
        try
        {
            var a = _frame; var kindA = _result.Kind;
            var other = _other is not null && _other.Source == path ? _other : null;
            var (b, cmp) = await Task.Run(() =>
            {
                var b = other ?? MasterFrame.Load(path);
                return (b, QualityCheck.Compare(a, b, kindA, QualityCheck.DetectKind(FrameInfo.FromMaster(b))));
            });
            _other = b;
            foreach (var l in cmp.Lines) CompareLines.Add(l);
            if (cmp.Difference is not null) Difference = ToBitmap(cmp.Difference);
        }
        catch (Exception ex) { CompareLines.Add("✗  Can't read the second file: " + ex.Message); }
        finally { IsBusy = false; }
    }

    private void Show(QualityCheck.Result r)
    {
        HeaderRows.Clear();
        foreach (var h in r.Header) HeaderRows.Add(h);
        StatLines.Clear();
        foreach (var l in r.Report.Lines()) StatLines.Add(l.TrimStart().Replace("Quality: ", ""));
        Verdicts.Clear();
        foreach (var v in r.Verdicts) Verdicts.Add(v);
        Preview = ToBitmap(r.Preview);
        PreviewNote = r.Frame.Width > r.Preview.Width
            ? $"Shrunk to {r.Preview.Width} × {r.Preview.Height}; stretched from the 0.5% to the 99.5% level."
            : "Stretched from the 0.5% to the 99.5% level.";
        Histogram = DrawHistogram(r.Histo, r.Report.Median);
        string F(double v) => v.ToString(Math.Abs(v) >= 1000 ? "0" : "0.##", CultureInfo.InvariantCulture);
        HistoLow = F(r.Histo.Low) + " ADU";
        HistoHigh = F(r.Histo.High) + " ADU";
        HasResult = true;
    }

    private void SetStatus(string text, IBrush brush) { Status = text; StatusBrush = brush; }

    private static WriteableBitmap ToBitmap(QualityCheck.GreyImage g)
    {
        var bmp = new WriteableBitmap(new PixelSize(g.Width, g.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fb = bmp.Lock();
        var row = new byte[g.Width * 4];
        for (int y = 0; y < g.Height; y++)
        {
            for (int x = 0; x < g.Width; x++)
            {
                byte v = g.Pixels[y * g.Width + x];
                row[x * 4] = v; row[x * 4 + 1] = v; row[x * 4 + 2] = v; row[x * 4 + 3] = 255;
            }
            Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, row.Length);
        }
        return bmp;
    }

    private const int HistW = 600, HistH = 150;

    private static WriteableBitmap DrawHistogram(QualityCheck.Histogram h, double median)
    {
        var px = new uint[HistW * HistH];
        const uint bg = 0xFF3B4252, bar = 0xFF88C0D0, mid = 0xFFEBCB8B;
        Array.Fill(px, bg);
        double max = h.Counts.Max();
        int bins = h.Counts.Length;
        for (int x = 0; x < HistW; x++)
        {
            int b = Math.Min(bins - 1, x * bins / HistW);
            int top = max > 0 ? (int)Math.Round(h.Counts[b] / max * (HistH - 4)) : 0;
            for (int y = HistH - top; y < HistH; y++) px[y * HistW + x] = bar;
        }
        if (median >= h.Low && median <= h.High)
        {
            int mx = (int)((median - h.Low) / (h.High - h.Low) * (HistW - 1));
            for (int y = 0; y < HistH; y += 2) px[y * HistW + mx] = mid;
        }
        var bmp = new WriteableBitmap(new PixelSize(HistW, HistH), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fb = bmp.Lock();
        var bytes = MemoryMarshal.AsBytes(px.AsSpan()).ToArray();
        for (int y = 0; y < HistH; y++) Marshal.Copy(bytes, y * HistW * 4, fb.Address + y * fb.RowBytes, HistW * 4);
        return bmp;
    }
}
