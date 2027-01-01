using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsCalibrator.Services;

namespace FitsCalibrator.ViewModels;

/// <summary>A computer that may use FITS Calibrator over Orbit.</summary>
public sealed record PairedComputerRow(string Id, string Machine, string Since);

/// <summary>Tools → Settings → Orbit (#35).</summary>
public partial class OrbitSettingsViewModel : ViewModelBase
{
    private readonly AppConfig _cfg = ConfigService.Current;
    private readonly OrbitHost _orbit;
    private readonly Func<Task> _apply;
    private readonly DispatcherTimer _clock;
    private DateTime _codeUntilUtc;
    private bool _closed;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanPair))] private bool _allowOrbit;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanPair))] private bool _allowLan;
    [ObservableProperty] private bool _idleEnd;
    [ObservableProperty] private decimal? _idleMinutes;

    /// <summary>"This computer: OBS-PC, 192.168.1.20", for typing on the other one.</summary>
    [ObservableProperty] private string _thisComputer = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasCode))] [NotifyPropertyChangedFor(nameof(CanPair))] private string _code = "";
    [ObservableProperty] private string _codeTime = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPairResult))] private string _pairResult = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanPair))] private bool _opening;
    public bool HasCode => Code.Length > 0;
    public bool HasPairResult => PairResult.Length > 0;
    public bool CanPair => AllowOrbit && AllowLan && !HasCode && !Opening;

    public ObservableCollection<PairedComputerRow> Paired { get; } = new();
    [ObservableProperty] private bool _nonePaired = true;

    public Action? CloseCallback { get; set; }

    /// <param name="apply">Starts or stops answering, as the saved settings say.</param>
    public OrbitSettingsViewModel(OrbitHost orbit, Func<Task> apply)
    {
        _orbit = orbit;
        _apply = apply;
        _allowOrbit = _cfg.AllowOrbit;
        _allowLan = _cfg.AllowOrbitLan;
        _idleEnd = _cfg.OrbitIdleEnd;
        _idleMinutes = _cfg.OrbitIdleMinutes;
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => ShowTimeLeft();
        _orbit.PairingEnded += OnPairingEnded;
        ShowThisComputer();
        LoadPaired();
    }

    private void Store()
    {
        _cfg.AllowOrbit = AllowOrbit;
        _cfg.AllowOrbitLan = AllowLan;
        _cfg.OrbitIdleEnd = IdleEnd;
        if (IdleMinutes is { } m) _cfg.OrbitIdleMinutes = (int)m;     // an emptied box keeps the old value
        ConfigService.Save();
        SessionLogService.Write($"[Settings] Orbit connections: {(AllowOrbit ? AllowLan ? "on, also from other computers" : "on" : "off")}; " +
                                (IdleEnd ? $"a session ends after {_cfg.OrbitIdleMinutes} min with no new frames" : "sessions end only when asked to"));
    }

    [RelayCommand]
    private void Save()
    {
        Store();
        _ = _apply();
        CloseCallback?.Invoke();
    }

    [RelayCommand] private void Cancel() => CloseCallback?.Invoke();

    /// <summary>The window has closed, however that was done.</summary>
    public void Closed()
    {
        _closed = true;
        _clock.Stop();
        _orbit.PairingEnded -= OnPairingEnded;
        _orbit.ClosePairing();
    }

    // ── Pairing ───────────────────────────────────────────────────────────────────────────
    /// <summary>Saves the settings (the other computer has to reach FITS Calibrator now) and shows a code.</summary>
    [RelayCommand]
    private async Task Pair()
    {
        if (!CanPair) return;
        PairResult = "";
        Opening = true;
        try
        {
            Store();
            await _apply();
            if (_closed) return;     // a code nobody sees must not be open
            if (!_orbit.IsLanRunning) { PairResult = "FITS Calibrator could not be opened to other computers. See the Activity Log on the Run tab."; return; }
            ShowThisComputer();
            var (code, until) = await Task.Run(_orbit.OpenPairing);
            if (_closed) { _orbit.ClosePairing(); return; }
            _codeUntilUtc = until;
            Code = code;
            ShowTimeLeft();
            _clock.Start();
        }
        catch (Exception ex) { PairResult = "No code could be made: " + ex.Message; }
        finally { Opening = false; }
    }

    [RelayCommand]
    private void StopPairing()
    {
        _orbit.ClosePairing();
        HideCode();
    }

    private void HideCode() { _clock.Stop(); Code = ""; CodeTime = ""; }

    private void ShowTimeLeft()
    {
        var left = _codeUntilUtc - DateTime.UtcNow;
        if (left > TimeSpan.Zero) { CodeTime = $"Valid for {(int)left.TotalMinutes}:{left.Seconds:00}"; return; }
        StopPairing();
        PairResult = "The code has run out. Press Pair a Computer for a new one.";
    }

    private void OnPairingEnded(bool ok, string machine) => Dispatcher.UIThread.Post(() =>
    {
        HideCode();
        PairResult = ok ? $"✓ Paired with {machine}." : "The pairing did not succeed: see the Activity Log. Press Pair a Computer for a new code.";
        LoadPaired();
    });

    [RelayCommand]
    private void Unpair(string id)
    {
        try { _orbit.Unpair(id); PairResult = ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { PairResult = "Could not unpair: " + ex.Message; }
        LoadPaired();
    }

    private void LoadPaired()
    {
        Paired.Clear();
        try { foreach (var c in _orbit.Paired) Paired.Add(new PairedComputerRow(c.Id, c.Machine, "since " + c.PairedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { PairResult = "The paired computers could not be read: " + ex.Message; }
        NonePaired = Paired.Count == 0;
    }

    private void ShowThisComputer()
    {
        var addresses = "";
        try
        {
            // Networks with a router: leaves out virtual ones (WSL, Hyper-V), whose addresses others can't reach.
            addresses = string.Join(" or ", NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
                .Select(n => n.GetIPProperties()).Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()));
        }
        catch (NetworkInformationException) { }
        ThisComputer = $"This computer: {Environment.MachineName}" + (addresses.Length > 0 ? $", {addresses}" : "") + (_orbit.IsLanRunning ? $", port {_orbit.LanPort}" : "");
    }
}
