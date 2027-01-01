using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using FitsCalibrator.Core.Pipeline;

namespace FitsCalibrator.ViewModels;

/// <summary>The Run tab's Batch: Monitor, Process Existing Files and Check Masters over several
/// folders. The masters are loaded once (by a "hub" pipeline that never watches anything); each row
/// gets a pipeline of its own (<see cref="CalibrationPipeline.ForFolder"/>) that shares them and
/// takes turns, one frame at a time. A row whose lights don't match the masters stops alone.</summary>
public partial class ProcessingViewModel
{
    private readonly List<(NightPlanRowViewModel Row, CalibrationPipeline P)> _planRuns = new();
    private bool _runCal, _runPs;

    private enum RowState { None, Queued, Waiting, Watching, Processing, Done, Ended, Stopped, Declined, Skipped, Failed, Cancelled }
    private readonly Dictionary<NightPlanRowViewModel, (RowState State, string Note)> _rowStates = new();

    private void SetRow(NightPlanRowViewModel r, RowState s, string note = "")
    {
        _rowStates[r] = (s, note);
        ShowRow(r);
    }

    private void ShowRow(NightPlanRowViewModel r)
    {
        var (s, note) = _rowStates.TryGetValue(r, out var v) ? v : (RowState.None, "");
        var counts = r.CountsText(_runCal, _runPs);
        string With(string head) => counts.Length > 0 ? $"{head} — {counts}" : head;
        bool anyFailed = r.CalFailed > 0 || r.PsFailed > 0;
        switch (s)
        {
            case RowState.Queued: r.SetStatus("Waiting its turn", BrushHint); break;
            case RowState.Waiting: r.SetStatus("⏳ Waiting for the folder to appear", BrushHint); break;
            case RowState.Watching: r.SetStatus(With("● Watching"), BrushAccent); break;
            case RowState.Processing: r.SetStatus(With("⚙ Processing"), BrushAccent); break;
            case RowState.Done: r.SetStatus(With("✓ Done"), anyFailed ? BrushWarn : BrushOk); break;
            case RowState.Ended: r.SetStatus(With("● Stopped"), anyFailed ? BrushWarn : BrushHint); break;
            case RowState.Stopped: r.SetStatus(With("✗ Stopped: the masters don't match these lights (see Errors & Warnings)"), BrushErr); break;
            case RowState.Declined: r.SetStatus("⚠ Skipped: Cancel was chosen at the header check", BrushWarn); break;
            case RowState.Skipped: r.SetStatus("⚠ Skipped: the folder doesn't exist", BrushWarn); break;
            case RowState.Failed: r.SetStatus("✗ " + note, BrushErr); break;
            case RowState.Cancelled: r.SetStatus(With("● Cancelled"), BrushHint); break;
            default: r.SetStatus("", BrushHint); break;
        }
    }

    private void ResetPlanRows(IReadOnlyList<NightPlanRowViewModel> active, RowState start)
    {
        _rowStates.Clear();
        foreach (var r in PlanRows)
        {
            r.ResetCounts();
            SetRow(r, active.Contains(r) ? start : RowState.None);
        }
        UpdatePlanTotals();
    }

    private void UpdatePlanTotals()
    {
        int cd = 0, cf = 0, ct = 0, pd = 0, pf = 0, pt = 0;
        foreach (var r in PlanRows) { cd += r.CalDone; cf += r.CalFailed; ct += r.CalTotal; pd += r.PsDone; pf += r.PsFailed; pt += r.PsTotal; }
        CalCounter = $"{cd} of {ct}"; CalFailed = cf.ToString(CultureInfo.InvariantCulture);
        PsCounter = $"{pd} of {pt}"; PsFailed = pf.ToString(CultureInfo.InvariantCulture);
    }

    private string WatchingText()
    {
        int n;
        lock (_planRuns) n = _planRuns.Count(x => !x.P.IsCancelled);
        int waiting = _rowStates.Count(kv => kv.Value.State == RowState.Waiting);
        return $"● Watching {n} folder{(n == 1 ? "" : "s")}" + (waiting > 0 ? $" ({waiting} not created yet)" : "");
    }

    private void CancelPlanRuns(RowState activeBecomes)
    {
        List<(NightPlanRowViewModel Row, CalibrationPipeline P)> runs;
        lock (_planRuns) { runs = _planRuns.ToList(); _planRuns.Clear(); }
        foreach (var (r, p) in runs)
        {
            p.Cancel();
            if (p.Summary() is { Length: > 0 } sum) _log.Info($"[{r.DisplayName}] {sum}");
        }
        foreach (var r in _rowStates.Keys.ToList())
            if (_rowStates[r].State is RowState.Watching or RowState.Waiting or RowState.Processing or RowState.Queued)
                SetRow(r, activeBecomes);
    }

    private void WirePlanRow(NightPlanRowViewModel r, CalibrationPipeline p, CalibrationPipeline hub, bool monitoring)
    {
        p.CountersChanged += (c, s) => Dispatcher.UIThread.Post(() =>
        {
            r.CalDone = c.Done; r.CalFailed = c.Failed; r.CalTotal = c.Total;
            r.PsDone = s.Done; r.PsFailed = s.Failed; r.PsTotal = s.Total; r.Skipped = p.Skipped;
            ShowRow(r);
            UpdatePlanTotals();
        });
        p.StatusChanged += s => Dispatcher.UIThread.Post(() =>
        {
            if (p.IsCancelled || (monitoring ? _monitor != hub : _batch != hub)) return;
            if (s.StartsWith("⚙", StringComparison.Ordinal)) SetStatus($"⚙  Processing [{r.DisplayName}] ...", BrushAccent);
            else if (monitoring) SetStatus(WatchingText(), BrushAccent);
        });
        if (monitoring)
            p.StopRequested += _ => Dispatcher.UIThread.Post(() =>
            {
                if (_monitor != hub) return;
                SetRow(r, RowState.Stopped);
                bool anyLeft;
                lock (_planRuns) anyLeft = _planRuns.Any(x => !x.P.IsCancelled);
                if (anyLeft) { SetStatus(WatchingText(), BrushAccent); return; }
                StopMonitorCore();
                SetStatus("✗ Masters don't match the lights in any Batch folder", BrushErr);
            });
    }

    // ── Monitor ───────────────────────────────────────────────────────────────────────────
    private void BeginPlanMonitoring()
    {
        var rows = EnabledPlanRows();
        var o = BuildOptions() with { InputDir = rows[0].InputDir.Trim(), OutputDir = rows[0].OutputDir.Trim() };
        var hub = new CalibrationPipeline(o, _log);
        _monitor = hub;
        _runCal = o.CalEnabled; _runPs = o.PlateSolveEnabled;
        lock (_planRuns) _planRuns.Clear();
        ResetPlanRows(rows, RowState.Queued);
        IsMonitoring = true;
        SetStatus($"● Watching {rows.Count} folder{(rows.Count == 1 ? "" : "s")}", BrushAccent);
        LogRunHeader("Monitoring STARTED (Batch)", o, rows);
        StartElapsedTimer();
        if (ScheduleStopEnabled) { _lastStopText = null; _stopTarget = null; OnTick(); }

        _ = Task.Run(async () =>
        {
            bool ok = hub.BuildMasters();
            if (hub.IsCancelled) return;
            if (!ok)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_monitor != hub) return;
                    StopMonitorCore();
                    SetStatus("✗ Missing calibration master", BrushErr);
                });
                return;
            }
            var tasks = new List<Task>();
            foreach (var r in rows)
            {
                var log = new PrefixedLog(_log, r.DisplayName);
                var child = hub.ForFolder(r.InputDir.Trim(), r.OutputDir.Trim(), log);
                lock (_planRuns) _planRuns.Add((r, child));
                if (hub.IsCancelled) { child.Cancel(); return; }   // Stop pressed while the rows were starting
                WirePlanRow(r, child, hub, monitoring: true);
                tasks.Add(RunRowMonitorAsync(r, child, log, hub));
            }
            await Task.WhenAll(tasks);
        });
    }

    private async Task RunRowMonitorAsync(NightPlanRowViewModel r, CalibrationPipeline p, IActivityLog log, CalibrationPipeline hub)
    {
        var output = r.OutputDir.Trim();
        try { Directory.CreateDirectory(output); }
        catch (Exception ex)
        {
            log.Error($"Cannot create the output folder {output}: {ex.Message}");
            p.Cancel();
            Dispatcher.UIThread.Post(() => { if (_monitor == hub) SetRow(r, RowState.Failed, "Cannot create the output folder"); });
            return;
        }
        if (!Directory.Exists(p.InputDir))
        {
            log.Info($"Waiting for the folder to appear: {p.InputDir}");
            Dispatcher.UIThread.Post(() => { if (_monitor == hub) { SetRow(r, RowState.Waiting); SetStatus(WatchingText(), BrushAccent); } });
            if (!await p.WaitForInputFolderAsync(TimeSpan.FromSeconds(15))) return;
            log.Info("The folder has appeared — watching it now.");
        }
        Dispatcher.UIThread.Post(() => { if (_monitor == hub && !p.IsCancelled) { SetRow(r, RowState.Watching); SetStatus(WatchingText(), BrushAccent); } });
        try { p.StartWatching(); }
        catch (Exception ex)
        {
            log.Error($"Cannot watch {p.InputDir}: {ex.Message}");
            p.Cancel();
            Dispatcher.UIThread.Post(() => { if (_monitor == hub) SetRow(r, RowState.Failed, "Cannot watch the folder: " + ex.Message); });
            return;
        }
        await p.ScanExistingAsync();
    }

    // ── Process Existing Files ────────────────────────────────────────────────────────────
    private async Task RunPlanBatchAsync()
    {
        var rows = EnabledPlanRows();
        var o = BuildOptions() with { InputDir = rows[0].InputDir.Trim(), OutputDir = rows[0].OutputDir.Trim() };
        var hub = new CalibrationPipeline(o, _log);
        _batch = hub;
        _runCal = o.CalEnabled; _runPs = o.PlateSolveEnabled;
        lock (_planRuns) _planRuns.Clear();
        ResetPlanRows(rows, RowState.Queued);
        IsBatchRunning = true;
        SetStatus("⚙  Processing ...", BrushAccent);
        LogRunHeader("Process Existing Files STARTED (Batch)", o, rows);
        StartElapsedTimer();

        bool failed = false;
        bool ok = await Task.Run(() => hub.BuildMasters());
        if (!ok) failed = !hub.IsCancelled;
        else
            foreach (var r in rows)
            {
                if (hub.IsCancelled) break;
                var log = new PrefixedLog(_log, r.DisplayName);
                var input = r.InputDir.Trim();
                if (!Directory.Exists(input))
                {
                    log.Warn($"Folder not found — skipped: {input}");
                    SetRow(r, RowState.Skipped);
                    continue;
                }
                try { Directory.CreateDirectory(r.OutputDir.Trim()); }
                catch (Exception ex)
                {
                    log.Error($"Cannot create the output folder {r.OutputDir.Trim()}: {ex.Message}");
                    SetRow(r, RowState.Failed, "Cannot create the output folder");
                    continue;
                }
                var child = hub.ForFolder(input, r.OutputDir.Trim(), log);
                lock (_planRuns) _planRuns.Add((r, child));
                if (ConfirmMismatchesFunc is not null)
                {
                    var name = r.DisplayName;
                    child.ConfirmMismatches = problems =>
                    {
                        var tcs = new TaskCompletionSource<bool>();
                        var list = new List<string> { $"Batch folder [{name}]: Cancel skips this folder; the others still run." };
                        list.AddRange(problems);
                        Dispatcher.UIThread.Post(async () => tcs.SetResult(await ConfirmMismatchesFunc(list)));
                        return tcs.Task;
                    };
                }
                WirePlanRow(r, child, hub, monitoring: false);
                SetRow(r, RowState.Processing);
                SetStatus($"⚙  Processing [{r.DisplayName}] ...", BrushAccent);
                await Task.Run(() => child.ScanExistingAsync());
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);   // counters posted by the row land first
                SetRow(r, hub.IsCancelled ? RowState.Cancelled : child.IsCancelled ? RowState.Declined : RowState.Done);
                lock (_planRuns) _planRuns.RemoveAll(x => x.P == child);
                log.Info(child.Summary());
                child.Dispose();
            }

        bool cancelled = hub.IsCancelled;
        CancelPlanRuns(RowState.Cancelled);
        _batch = null;
        hub.Dispose();
        IsBatchRunning = false;
        StopElapsedTimer();
        if (failed) SetStatus("✗ Missing calibration master", BrushErr);
        else SetStatus(cancelled ? "● Idle (batch cancelled)" : "● Idle", BrushHint);
        _log.Info(cancelled ? "Process Existing Files CANCELLED" : "Process Existing Files DONE");
        _log.Info(new string('=', 60));
    }

    // ── Check Masters ─────────────────────────────────────────────────────────────────────
    private async Task CheckPlanMastersAsync()
    {
        var rows = EnabledPlanRows();
        var o = BuildOptions() with { InputDir = rows[0].InputDir.Trim(), OutputDir = rows[0].OutputDir.Trim(), PlateSolveEnabled = false };
        var hub = new CalibrationPipeline(o, _log);
        _batch = hub;
        IsBatchRunning = true;
        SetStatus("⚙  Checking masters ...", BrushAccent);
        LogRunHeader("Check Masters (header check only — nothing is calibrated)", o, rows);
        int problems = 0, checkedRows = 0, rowsWithProblems = 0;
        bool mastersOk = await Task.Run(() =>
        {
            if (!hub.BuildMasters()) return false;
            foreach (var r in rows)
            {
                if (hub.IsCancelled) break;
                var log = new PrefixedLog(_log, r.DisplayName);
                if (!Directory.Exists(r.InputDir.Trim())) { log.Warn($"Folder not found — not checked: {r.InputDir.Trim()}"); continue; }
                using var child = hub.ForFolder(r.InputDir.Trim(), r.OutputDir.Trim(), log);
                int n = child.CheckOnly();
                if (n < 0) continue;
                checkedRows++;
                problems += n;
                if (n > 0) rowsWithProblems++;
            }
            return true;
        });
        bool cancelled = hub.IsCancelled;
        _batch = null;
        hub.Dispose();
        IsBatchRunning = false;
        if (cancelled) SetStatus("● Idle (check cancelled)", BrushHint);
        else if (!mastersOk) SetStatus("✗ Missing calibration master", BrushErr);
        else if (checkedRows == 0) SetStatus("⚠ No lights to check in the Batch folders", BrushWarn);
        else if (problems == 0) SetStatus($"✓ Masters match the lights in {checkedRows} folder{(checkedRows == 1 ? "" : "s")}", BrushOk);
        else SetStatus($"⚠ {problems} master problem{(problems == 1 ? "" : "s")} in {rowsWithProblems} folder{(rowsWithProblems == 1 ? "" : "s")} — see Errors & Warnings", BrushWarn);
        _log.Info(new string('=', 60));
    }
}
