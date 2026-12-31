using System.Diagnostics.Eventing.Reader;
using System.Text.Json;

namespace DHelper;

/// <summary>
/// Heat guard and crash record, for any program, not only games.
///
/// Why: on 2026-12-15 a local AI model (Ollama, Vulkan) kept the RX 6800M at full load for minutes and the laptop
/// went black twice (power still on; Kernel-Power 41). Game mode never noticed: the work drew no frames and used
/// little CPU, so the desktop saver kept Silent with the normal fan curve, and the firmware reports no GPU
/// temperature on this model. <see cref="GpuMonitor"/> now supplies GPU temperature and load.
///
/// Guard, checked every second:
///   1. Fans:    GPU at or above <see cref="AppConfig.GpuHotC"/> (or the CPU within 3 °C of its limit under load)
///               for 5 s: the aggressive fan curve, whatever the fan-boost option says (this is protection, not tuning).
///   2. Cooling: GPU at or above <see cref="AppConfig.GpuCriticalC"/> for 3 s, or still hot after 2 min of max fans:
///               Silent mode, which on ASUS also lowers the GPU's power limit, plus a warning. Nothing else may
///               change the mode meanwhile (desktop saver and game controllers hold).
///   3. Back:    a minute well below the hot threshold undoes one step at a time.
///
/// Crash record: every 5 s the last 5 minutes of readings go to blackbox.json. At start, if Windows logged an
/// unexpected shutdown after the last reading, D-Helper says what the laptop was doing just before it.
/// </summary>
public sealed partial class GameController
{
    public enum GuardState { Normal, Fans, Cooling }

    private readonly GpuMonitor _gpu = new();
    public GpuMonitor.Reading? LastGpu { get; private set; }
    public GuardState Guard { get; private set; } = GuardState.Normal;
    /// <summary>Set when the guard has to cut power; MainForm shows it as a tray balloon once.</summary>
    public string? HeatAlert { get; private set; }
    public void DismissHeatAlert() => HeatAlert = null;

    private int _guardHotSec, _guardCritSec, _guardCalmSec, _guardFansSec;
    private DateTime _guardCurveAt;
    private float _guardPeakGpu;

    private bool GuardHolding => Guard == GuardState.Cooling;

    private void SampleGpu()
    {
        try { LastGpu = _gpu.Read(); }
        catch (Exception ex) { LastGpu = null; Log.Write("GPU read failed: " + ex.Message); }
    }

    private void UpdateHeatGuard()
    {
        if (!_config.HeatGuard)
        {
            if (Guard != GuardState.Normal) GuardRelease("heat guard turned off");
            return;
        }
        float? gpu = LastGpu?.TempC;
        var t = LastTelemetry;
        float cpuLimit = t == null ? 95 : (_appliedTctl > 0 ? HeatLimitC : t.TctlLimit);
        bool cpuHot = t != null && t.TctlValue >= cpuLimit - 3 && LastCpuLoad >= GamingLoadPct;
        // Comparing with the player's own CPU limit for 20 s (HardwarePilot) isn't worth a minute of full fans; the CPU's limit still holds.
        if (_pilot.Rechecking) cpuHot = false;
        bool gpuHot = gpu >= _config.GpuHotC;
        bool gpuCrit = gpu >= _config.GpuCriticalC;
        // Calm mirrors the triggers. The CPU must not block it just for sitting at its limit at light load: on this
        // G513QY it idles at its 90 °C Silent limit (15 % load, max fans; 2026-12-15), the firmware holding it there.
        // The GPU's 10 °C margin only applies once the GPU itself got hot in this episode. A guard the CPU set off must
        // not be held by a GPU that never reached its hot mark: DOOM (2026-12-25) touched 95 °C on the CPU once, then
        // ran 4 minutes on max fans with the CPU at ~81 °C and the GPU at 79-80 °C, never under the 75 °C release line.
        float gpuRelease = _guardPeakGpu >= _config.GpuHotC ? _config.GpuHotC - 10 : _config.GpuHotC;
        bool calm = (gpu == null || gpu < gpuRelease) && !cpuHot;

        _guardHotSec = gpuHot || cpuHot ? _guardHotSec + 1 : 0;
        _guardCritSec = gpuCrit ? _guardCritSec + 1 : 0;
        _guardCalmSec = calm ? _guardCalmSec + 1 : 0;
        if (gpu is float g) _guardPeakGpu = Guard == GuardState.Normal ? g : Math.Max(_guardPeakGpu, g);

        string what = gpuHot || gpuCrit ? $"GPU at {gpu:F0}°C" + (LastGpu?.TopProcess is string p ? $" ({p}, {LastGpu.LoadPct}% load)" : "")
            : t != null ? $"CPU at {t.TctlValue:F0}°C" : "hot";

        switch (Guard)
        {
            case GuardState.Normal when _guardCritSec >= 3:
                GuardFans(what);
                GuardCool($"{what}, above the {_config.GpuCriticalC}°C safety line");
                break;
            case GuardState.Normal when _guardHotSec >= 5:
                GuardFans(what);
                break;
            case GuardState.Fans:
                _guardFansSec++;
                if (_guardCritSec >= 3) GuardCool($"{what}, above the {_config.GpuCriticalC}°C safety line");
                else if (gpuHot && _guardFansSec >= 120) GuardCool($"{what} after 2 minutes of max fans");
                else if (_guardCalmSec >= 60) GuardRelease($"cooled down ({TempSummary()})");
                else ReassertGuardCurve();
                break;
            case GuardState.Cooling:
                if (_guardCalmSec >= 60)
                {
                    RestoreModeAfterGuard();
                    Guard = GuardState.Fans;
                    _guardFansSec = 0;
                    _guardCalmSec = 0;
                    ApplyGuardCurve();
                    AddEvent("good", $"Heat guard: cooled to {TempSummary()}, power back to normal; fans stay high for a minute more");
                    Log.Write("Heat guard: Cooling -> Fans");
                }
                else
                {
                    if (_acpiModeByGuard != AsusAcpi.ModeSilent) { _acpi.SetPerformanceMode(AsusAcpi.ModeSilent); _acpiModeByGuard = AsusAcpi.ModeSilent; ApplyGuardCurve(); }
                    ReassertGuardCurve();
                }
                break;
        }
    }

    private int _acpiModeByGuard = -1;

    private void GuardFans(string why)
    {
        Guard = GuardState.Fans;
        _guardFansSec = 0;
        _guardCalmSec = 0;
        ApplyGuardCurve();
        AddEvent("action", $"Heat guard: fans to maximum ({why})");
        Log.Write($"Heat guard: fans ({why})");
    }

    private void GuardCool(string why)
    {
        Guard = GuardState.Cooling;
        _guardCalmSec = 0;
        _acpi.SetPerformanceMode(AsusAcpi.ModeSilent); // lowest CPU and GPU power limits
        _acpiModeByGuard = AsusAcpi.ModeSilent;
        ApplyGuardCurve();                            // a mode change resets the fan curve
        string text = $"{why}: switched to Silent to cut CPU and GPU power. Lift the laptop's back for airflow.";
        AddEvent("warn", "Heat guard: " + text);
        HeatAlert = text;
        Log.Write("Heat guard: COOLING " + why);
    }

    private void GuardRelease(string why)
    {
        if (Guard == GuardState.Cooling) RestoreModeAfterGuard();
        Guard = GuardState.Normal;
        _guardFansSec = _guardHotSec = _guardCritSec = _guardCalmSec = 0;
        // Setting the mode in effect restores its firmware fan curve (unless the game's own boost still wants max).
        if (!_coolingBoost) _acpi.SetPerformanceMode(ModeInEffect());
        AddEvent("info", $"Heat guard: fans back to normal ({why})");
        Log.Write($"Heat guard: normal ({why})");
    }

    private void RestoreModeAfterGuard()
    {
        _acpiModeByGuard = -1;
        if (ActiveGame != null) _acpi.SetPerformanceMode(_currentMode >= 0 ? _currentMode : AsusAcpi.ModeTurbo);
        else if (_config.DesktopSaver && !_saverPaused) { _desktopMode = -1; _lastDesktopEventMode = -1; } // saver re-decides next tick
        else _acpi.SetPerformanceMode(_config.PerformanceMode);
    }

    private int ModeInEffect() =>
        ActiveGame != null ? (_currentMode >= 0 ? _currentMode : AsusAcpi.ModeTurbo)
        : _desktopMode >= 0 ? _desktopMode : _config.PerformanceMode;

    private void ApplyGuardCurve()
    {
        _acpi.SetFanCurves(BoostCurve);
        _guardCurveAt = DateTime.Now;
    }

    // Other code may switch the mode (desktop saver, game budget), which resets the curve: put it back regularly.
    private void ReassertGuardCurve()
    {
        if ((DateTime.Now - _guardCurveAt).TotalSeconds >= 15) ApplyGuardCurve();
    }

    private string TempSummary()
    {
        var parts = new List<string>();
        if (LastGpu?.TempC is float g) parts.Add($"GPU {g:F0}°C");
        if (LastTelemetry is { } t) parts.Add($"CPU {t.TctlValue:F0}°C");
        return parts.Count == 0 ? "no readings" : string.Join(", ", parts);
    }

    // ---------- crash record ----------

    public sealed record BlackBoxSample(
        DateTime Time, float? CpuC, float? CpuLimitC, int CpuLoad, float? CpuW, int ClockMhz,
        float? GpuC, int GpuLoad, string? GpuProcess, int CpuFan, int GpuFan, string Mode, string Guard, string? Game, int Undervolt);

    private static string BlackBoxPath => Path.Combine(AppConfig.Folder, "blackbox.json");
    private static string CrashReportPath => Path.Combine(AppConfig.Folder, "crash-reports.txt");
    private readonly Queue<BlackBoxSample> _blackBox = new();
    private int _blackBoxTick;
    private const int BlackBoxEverySec = 5, BlackBoxKeep = 60; // 5 minutes

    private void RecordBlackBox()
    {
        if (++_blackBoxTick % BlackBoxEverySec != 0) return;
        var t = LastTelemetry;
        _blackBox.Enqueue(new BlackBoxSample(DateTime.Now, t?.TctlValue, t?.TctlLimit, LastCpuLoad, t?.SlowValue, _clockMhz,
            LastGpu?.TempC, LastGpu?.LoadPct ?? 0, LastGpu?.TopProcess,
            _acpi.GetFanRpm(AsusAcpi.FanCpu), _acpi.GetFanRpm(AsusAcpi.FanGpu),
            ModeName(ModeInEffect()), Guard.ToString(), ActiveGame, _phase == Phase.GameUndervolted ? _appliedUv : 0));
        while (_blackBox.Count > BlackBoxKeep) _blackBox.Dequeue();
        try
        {
            // Written through to disk and swapped in whole: after a hard crash the file is the last complete record.
            Directory.CreateDirectory(AppConfig.Folder);
            string tmp = BlackBoxPath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                JsonSerializer.Serialize(fs, _blackBox.ToArray());
            File.Move(tmp, BlackBoxPath, overwrite: true);
        }
        catch (Exception ex) { Log.Write("Black box write failed: " + ex.Message); }
    }

    /// <summary>At start: did Windows go down unexpectedly after the last record? Then explain what was going on.</summary>
    private string? CheckLastCrash()
    {
        BlackBoxSample[]? samples;
        try
        {
            if (!File.Exists(BlackBoxPath)) return null;
            samples = JsonSerializer.Deserialize<BlackBoxSample[]>(File.ReadAllText(BlackBoxPath));
        }
        catch { return null; }
        if (samples == null || samples.Length == 0) return null;
        var last = samples[^1];
        DateTime? crash = UnexpectedShutdownAfter(last.Time);
        try { File.Move(BlackBoxPath, BlackBoxPath.Replace(".json", "-previous.json"), overwrite: true); } catch { }
        if (crash == null) return null;

        var recent = samples.Where(s => s.Time >= last.Time.AddMinutes(-1)).ToArray();
        float? gpuPeak = recent.Max(s => s.GpuC), cpuPeak = recent.Max(s => s.CpuC);
        int gpuLoad = recent.Max(s => s.GpuLoad), cpuLoad = recent.Max(s => s.CpuLoad);
        string? proc = recent.Select(s => s.GpuProcess).LastOrDefault(p => p != null);
        float cpuLimit = last.CpuLimitC ?? 95;

        string facts = $"in the last minute: GPU up to {Fmt(gpuPeak)} at up to {gpuLoad}% load{(proc != null ? $" ({proc})" : "")}, " +
            $"CPU up to {Fmt(cpuPeak)} at up to {cpuLoad}% load, fans {last.CpuFan}/{last.GpuFan} rpm, {last.Mode} mode" +
            (last.Game != null ? $", {last.Game} running" : "") + (last.Undervolt != 0 ? $", undervolt {last.Undervolt} on" : "") + ".";
        string verdict =
            gpuPeak >= _config.GpuCriticalC ? "Most likely the GPU overheating."
            : cpuPeak >= cpuLimit ? "The CPU was at its temperature limit; heat is a likely cause."
            : last.Undervolt != 0 ? "Temperatures were normal; the undervolt is the more likely cause."
            : gpuLoad >= 50 ? "Temperatures were normal, so probably not heat: more likely a graphics driver hang under heavy GPU load."
            : "Temperatures were normal, so probably not heat.";
        string report = $"Windows went down unexpectedly around {last.Time:HH:mm} on {last.Time:yyyy-MM-dd}. {verdict} Just before, {facts}";
        try { File.AppendAllText(CrashReportPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {report}{Environment.NewLine}"); } catch { }
        Log.Write("CRASH RECORD: " + report);
        return report;

        static string Fmt(float? c) => c is float v ? $"{v:F0}°C" : "unknown";
    }

    private static DateTime? UnexpectedShutdownAfter(DateTime lastSample)
    {
        try
        {
            // Kernel-Power 41: rebooted without a clean shutdown. EventLog 6008: previous shutdown was unexpected.
            string query = $"*[System[(EventID=41 or EventID=6008) and TimeCreated[@SystemTime>='{lastSample.ToUniversalTime():o}']]]";
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query));
            for (EventRecord? e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
                using (e)
                    if (e.ProviderName is "Microsoft-Windows-Kernel-Power" or "EventLog") return e.TimeCreated;
        }
        catch { }
        return null;
    }
}
