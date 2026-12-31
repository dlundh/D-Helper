using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;

namespace DHelper;

/// <summary>
/// The performance brain. Every second it reads the CPU's power/thermal table, effective clock, load and fans,
/// decides whether the laptop is throttling, and - while a listed game runs - fixes it automatically:
///
///   1. Game starts: Turbo + CPU temperature limit.
///   2. Undervolt (default -40) applied after 3 s of >= 25 % load, or IMMEDIATELY if throttling is detected.
///      It is only removed when the CPU is truly idle (< 12 % for 5 s, e.g. alt-tabbed) because a deep offset
///      that is stable under load can crash at idle. Game exit always restores the safe offset.
///   3. Thermal limit reached: fans go to the aggressive curve at once.
///   4. Still throttling 15 s later with both fixes active: concrete suggestions (with one-click actions).
///
/// Crash guard: a marker file exists while the deep offset is active. If D-Helper starts and finds it,
/// Windows went down with the offset applied, so the game offset is made 5 less aggressive.
/// WHEA hardware-error events seen while the offset is active do the same immediately.
/// </summary>
public sealed partial class GameController : IDisposable
{
    public enum Phase { Off, Waiting, GameIdle, GameUndervolted, Unavailable }
    public enum Health { Unknown, Idle, Optimal, Watch, Throttling }

    public sealed record Event(DateTime Time, string Kind, string Text);           // Kind: info | action | warn | good
    public sealed record Advice(string Id, string Text, string? ActionLabel);

    public sealed record Snapshot(
        Phase Phase, string StatusText, string? Game, Health Health, string HealthTitle, string HealthDetail,
        int CpuLoad, float? Tctl, float? TctlLimit, float? PowerW, float? PowerLimitW,
        int ClockMhz, int PeakClockMhz, int MaxClockMhz, int CpuFanRpm, int GpuFanRpm,
        bool ThermalLimited, bool PowerLimited, bool ClockDrop,
        bool UndervoltActive, int UndervoltValue, bool CoolingBoost, bool SmuReady, string SmuStatus,
        int? PowerCapW, int LagCount, string LearningStatus,
        double? Fps, double? FpsLow, int TargetFps, string Strategy, int? BudgetW, int? SavingW, string? ModeName, bool GameForeground,
        double? LastGameFps, double? LastGameFpsLow, int? LastGameFpsAgeSec,
        IReadOnlyList<Event> Events, IReadOnlyList<Advice> Advice, string? CrashGuardMessage,
        float? GpuTemp, int GpuLoad, string? GpuProcess, string? GpuName, string HeatGuard, int GpuHotC, int GpuCriticalC);

    /// <summary>Efficient = hold the FPS target with the least power. Performance = the game needs everything.</summary>
    public enum Strategy { None, Efficient, Performance, Manual }   // Manual: the user picked the mode during this game

    private readonly AsusAcpi _acpi;
    private readonly RyzenSmu _smu;
    private readonly AppConfig _config;
    private readonly System.Threading.Timer _timer;
    private readonly object _tickLock = new();
    private readonly LinkedList<Event> _events = new();
    private List<Advice> _advice = new();

    private Phase _phase = Phase.Off;
    private Health _health = Health.Unknown;
    private string _healthTitle = "Starting…", _healthDetail = "";
    private int _highLoadSeconds, _lowLoadSeconds, _hotSeconds, _coolSeconds, _throttleSeconds;
    private bool _coolingBoost, _clockDrop;
    private int _modeBeforeGame = -1;
    private int _originalTctlLimit = 93;
    private int _appliedTctl = -1;   // limit currently in the SMU during a game
    private int _appliedUv;          // offset currently in the SMU while undervolted
    private DateTime _uvAppliedAt, _lastReassert, _lastReassertEvent;

    // Steady clocks: auto power cap. Original limits are captured when the game starts and restored after.
    private int? _capW;
    private int _origStapmW, _origSlowW, _origFastW;
    private int _wallSeconds, _headroomSeconds;
    private DateTime _lastCapChange, _lastCapReassert;

    // Lag reports (hotkey / button)
    private int _lagCount;
    private bool _lagMark;

    // Learning: best cap per game + continuous speed search
    private readonly CapLearner _learner = new();
    private int? _learnedStartCap;
    private int _loadedSeconds;
    public CapLearner Learner => _learner;

    // FPS + automatic game detection
    private readonly FpsMonitor _fps = new();
    private int _gamePid, _candidatePid, _candidateSeconds;
    private double? _fpsAvg, _fpsLow;
    private bool _gameForeground = true;   // games throttle FPS when tabbed out: those seconds don't count
    private double? _lastFgFps, _lastFgLow; // last real (in-game) reading, shown while you look at the dashboard
    private DateTime _lastFgTime;

    // Efficiency controller: one power budget (W) that also picks the performance mode
    private Strategy _strategy = Strategy.None;
    private int _budgetW, _currentMode = -1;
    private int _tightSeconds, _comfySeconds, _noFpsSeconds, _maxedSeconds, _recoverSeconds, _stableBudgetSeconds;
    private DateTime _lastBudgetChange, _lastBudgetEvent;
    private int _onTargetSeconds, _probeFloorW, _probeFromW;     // probing down while the FPS target holds
    private DateTime _probeFloorUntil;
    private bool _lastStepWasProbe;
    private long _prevIdle, _prevTotal;
    private StreamWriter? _csv;

    // Effective clock = base clock x "% Processor Performance"; peak tracked under load.
    private readonly PerformanceCounter? _perfCounter;
    private readonly int _baseMhz;
    private int _clockMhz, _peakClockMhz;
    private const int MaxBoostMhz = 4800; // Ryzen 9 5980HX

    public Phase CurrentPhase => _phase;
    public string StatusText { get; private set; } = "Off";
    public RyzenSmu.Telemetry? LastTelemetry { get; private set; }
    public int LastCpuLoad { get; private set; }
    public string? ActiveGame { get; private set; }
    public string? CrashGuardMessage { get; private set; }
    public event Action? Changed;

    private static string MarkerPath => Path.Combine(AppConfig.Folder, "uv_active.marker");

    // Load gate. Entering is quick; leaving needs real idle, so the undervolt stays on through normal play.
    // Undervolt gate. A deep Curve Optimizer offset is only stable while every core stays busy: on 2026-11-21
    // -40 crashed Windows ~7 s after being applied in WoW at 26-58 % bursty load (cores dropping into low-power
    // states). So it is only applied in max-performance (CPU-bound) games after 10 s at >= 60 % load, and removed
    // the moment load falls under 40 %. Efficient (light) games never get it.
    private const int EnterLoadPct = 60, EnterSeconds = 10, ExitLoadPct = 40, ExitSeconds = 1;
    private const int GamingLoadPct = 25;

    // Aggressive cooling curve (temps °C then duty %), used when the CPU nears the target.
    private static readonly byte[] BoostCurve = { 30, 45, 55, 62, 68, 74, 80, 86, 25, 40, 55, 70, 85, 100, 100, 100 };

    // Quiet curve for Turbo while there is plenty of thermal headroom. The firmware's Turbo curve runs the fans at
    // their maximum (~6300 rpm) from ~77 °C, 15 °C below the limit (PoE2, 2026-12-19). This one ramps gently
    // (55 % at 80 °C) and still reaches 100 % at 93 °C, so it settles a few degrees hotter instead of running flat out.
    private static readonly byte[] QuietCurve = { 50, 60, 68, 74, 80, 85, 89, 93, 20, 28, 36, 45, 55, 70, 88, 100 };
    private const int QuietEnterMarginC = 12, QuietExitMarginC = 4, QuietEnterSeconds = 30, QuietExitSeconds = 3;
    private const int QuietGpuEnterMarginC = 10, QuietGpuExitMarginC = 5, QuietRetrySeconds = 180, QuietReassertSeconds = 15;
    private bool _quietFans;
    private int _quietOkSeconds, _quietHotSeconds;
    private DateTime _quietCurveAt, _quietRetryAt;

    public GameController(AsusAcpi acpi, RyzenSmu smu, AppConfig config)
    {
        _acpi = acpi;
        _smu = smu;
        _config = config;
        _baseMhz = ReadBaseMhz();
        try { _perfCounter = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total"); _perfCounter.NextValue(); }
        catch { _perfCounter = null; }
        CheckCrashMarker();
        if (CheckLastCrash() is string crash)
        {
            AddEvent("warn", crash);
            CrashGuardMessage = CrashGuardMessage == null ? crash : CrashGuardMessage + " " + crash;
        }
        _fps.Start();
        AddEvent("info", "D-Helper started" + (_smu.IsReady ? "" : " (Game mode unavailable: " + _smu.Status + ")")
            + (_fps.IsRunning ? "" : " (FPS monitor " + _fps.Status + ")"));
        _timer = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
    }

    // ---------- public API for the UI ----------

    public Snapshot GetSnapshot()
    {
        lock (_events)
        {
            var t = LastTelemetry;
            return new Snapshot(_phase, StatusText, ActiveGame, _health, _healthTitle, _healthDetail,
                LastCpuLoad, t?.TctlValue, t?.TctlLimit, t?.SlowValue, t?.SlowLimit,
                _clockMhz, _peakClockMhz, MaxBoostMhz,
                _acpi.GetFanRpm(AsusAcpi.FanCpu), _acpi.GetFanRpm(AsusAcpi.FanGpu),
                t?.ThermalLimited == true && LastCpuLoad >= GamingLoadPct, t?.PowerLimited == true && LastCpuLoad >= GamingLoadPct, _clockDrop,
                _phase == Phase.GameUndervolted, _phase == Phase.GameUndervolted ? _appliedUv : _config.SafeUndervolt,
                _coolingBoost, _smu.IsReady, _smu.Status,
                _capW, _lagCount, _phase is Phase.GameIdle or Phase.GameUndervolted
                    ? (_strategy == Strategy.Efficient ? EfficientStatus()
                        : _strategy == Strategy.Manual ? $"Your pick · {ModeName(_currentMode)} · automatic again when {ActiveGame} closes"
                        : _learner.Status) : "",
                _fpsAvg, _fpsLow, _config.TargetFps, _strategy.ToString(),
                _strategy == Strategy.Efficient ? _budgetW : _capW,
                _strategy == Strategy.Efficient && _origSlowW > 0 && t != null ? Math.Max(0, (int)(_origSlowW - t.SlowValue)) : null,
                ActiveGame != null ? (_currentMode >= 0 ? ModeName(_currentMode) : null) : (_desktopMode >= 0 ? ModeName(_desktopMode) : null),
                _gameForeground,
                _lastFgFps, _lastFgLow, _lastFgFps != null ? (int)(DateTime.Now - _lastFgTime).TotalSeconds : null,
                _events.ToList(), _advice.ToList(), CrashGuardMessage,
                LastGpu?.TempC, LastGpu?.LoadPct ?? 0, LastGpu?.TopProcess, LastGpu?.Name, Guard.ToString(), _config.GpuHotC, _config.GpuCriticalC);
        }
    }

    /// <summary>Runs a suggestion's one-click action.</summary>
    public void RunAdvice(string id)
    {
        lock (_tickLock)
        {
            switch (id)
            {
                case "raise-limit":
                    _config.GameTempTarget = 100;
                    _config.Save();
                    AddEvent("action", "CPU limit raised to 100°C (from suggestion)");
                    break;
                case "enable-game-mode":
                    _config.GameModeEnabled = true;
                    _config.Save();
                    AddEvent("action", "Game mode turned on (from suggestion)");
                    break;
                case "turbo":
                    _acpi.SetPerformanceMode(AsusAcpi.ModeTurbo);
                    _config.PerformanceMode = AsusAcpi.ModeTurbo;
                    _config.Save();
                    AddEvent("action", "Switched to Turbo (from suggestion)");
                    break;
            }
            _advice.RemoveAll(a => a.Id == id);
        }
        Changed?.Invoke();
    }

    public void DismissCrashGuard() => CrashGuardMessage = null;

    // ---------- crash guard ----------

    private void CheckCrashMarker()
    {
        if (!File.Exists(MarkerPath)) return;
        int old = _config.GameUndervolt;
        _config.GameUndervolt = Math.Min(0, old + 5);
        _config.Save();
        File.Delete(MarkerPath);
        CrashGuardMessage = $"Windows went down while the {old} undervolt was active. Game undervolt reduced to {_config.GameUndervolt}.";
        Log.Write("CRASH GUARD: " + CrashGuardMessage);
        AddEvent("warn", CrashGuardMessage);
    }

    private static bool WheaErrorsSince(DateTime since)
    {
        try
        {
            string query = $"*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[@SystemTime>='{since.ToUniversalTime():o}']]]";
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query));
            return reader.ReadEvent() != null;
        }
        catch { return false; }
    }

    // ---------- main loop (1 s) ----------

    private void Tick()
    {
        if (!Monitor.TryEnter(_tickLock)) return;
        try
        {
            LastCpuLoad = SampleCpuLoad();
            SampleClock();
            _fps.EnsureRunning();
            LastTelemetry = _smu.IsReady ? _smu.ReadTelemetry() : null;
            SampleGpu();
            UpdateHeatGuard();

            if (GuardHolding) { } // the heat guard owns the mode until things cool down
            else if (ActiveGame == null) UpdateDesktopSaver();
            else _desktopMode = -1; // the game owns the mode; re-evaluate after it closes

            if (!_smu.IsReady)
            {
                SetPhase(Phase.Unavailable, "Game mode needs administrator rights (" + _smu.Status + ")");
            }
            else if (!_config.GameModeEnabled)
            {
                if (_phase is Phase.GameIdle or Phase.GameUndervolted) LeaveGame("Game mode turned off");
                SetPhase(Phase.Off, "Game mode is off");
            }
            else
            {
                string? game = DetectGame();
                if (game == null)
                {
                    if (_phase is Phase.GameIdle or Phase.GameUndervolted) LeaveGame($"{ActiveGame} closed");
                    SetPhase(Phase.Waiting, "Waiting for a game (detected automatically)");
                }
                else
                {
                    if (_phase is not (Phase.GameIdle or Phase.GameUndervolted)) EnterGame(game);
                    SampleFps();
                    TrackLoads();
                    bool manual = _strategy == Strategy.Manual;
                    // Manual: the picked mode's own firmware limits apply, so don't push our CPU limit over them.
                    if (manual) { if (LastTelemetry is { } mt) _appliedTctl = (int)Math.Round(mt.TctlLimit); }
                    else ApplyLiveChanges();
                    UpdateHardThrottleGuard();
                    UpdateUndervoltGate();
                    if (!GuardHolding) UpdateCooling(); else StopQuietFans("heat guard", restoreCurve: false);
                    // During a firmware hard throttle every reading is meaningless (0.4 GHz, single-digit FPS): hold.
                    // While the heat guard holds Silent, power controllers would only fight it: hold too.
                    if (Collapsed || GuardHolding || manual) { }
                    else if (_perfTrial != null) { if (_strategy == Strategy.Performance) UpdatePowerCap(); UpdatePerfTrial(); }
                    else if (_strategy == Strategy.Efficient) UpdateEfficiency();
                    else { UpdatePowerCap(); CheckEfficiencyReturn(); }
                    if (!Collapsed && !GuardHolding && !manual) UpdateCeilingRecovery();
                    ReassertCeiling();
                    WriteCsv();
                    string fps = _fpsAvg is double f ? $"{f:F0} fps · " : "";
                    string uv = _phase == Phase.GameUndervolted ? $"undervolt {_appliedUv} on" : "undervolt waiting for load";
                    SetPhase(_phase, $"{ActiveGame} · {fps}{uv}{(_coolingBoost ? " · fan boost" : _quietFans ? " · quiet fans" : "")}");
                }
            }

            AssessHealth();
            RecordBlackBox();
        }
        catch (Exception ex)
        {
            Log.Write("Game controller error: " + ex.Message);
            SafeRevert();
        }
        finally
        {
            Monitor.Exit(_tickLock);
        }
        Changed?.Invoke();
    }

    // ---------- desktop saver ----------
    // No game: Silent (lowest power limits and fan curve). Sustained heavy work (>= 70 % for 20 s) steps up to
    // Balanced so it isn't sluggish; 60 s under 25 % goes back to Silent. Only transitions write the mode, so a
    // manual pick (dashboard or Fn+F5) stands until the next transition.
    private int _desktopMode = -1, _desktopBusySeconds, _desktopQuietSeconds;
    private bool _saverPaused;
    private const int DesktopBusyPct = 70, DesktopBusySec = 20, DesktopQuietPct = 25, DesktopQuietSec = 60;

    /// <summary>
    /// The user picked a mode by hand: keep it until the next game ends. During a game this used to be undone at
    /// once: the game controller kept its own mode (shown on the buttons) and re-applied it on fan-curve and heat
    /// guard changes, so Silent or Balanced could not be chosen (2026-12-25). Now the pick wins for that game.
    /// </summary>
    public void UserPickedMode(int mode)
    {
        lock (_tickLock)
        {
            _saverPaused = true;
            _desktopMode = -1;
            if (_phase is not (Phase.GameIdle or Phase.GameUndervolted) || ActiveGame == null) return;
            _strategy = Strategy.Manual;
            _perfTrial = null;
            _step = null;
            _currentMode = mode;   // everything that restores "the mode in effect" now restores this one
            _capW = null;          // the mode change rewrote the power limits: the firmware's own apply
            _coolingBoost = false;
            StopQuietFans("you picked a mode", restoreCurve: false);
            RemoveUndervolt();
            _phase = Phase.GameIdle;
            AddEvent("action", $"{ModeName(mode)} picked by hand: D-Helper leaves the mode and power to you until {ActiveGame} closes");
        }
    }

    public void DesktopSaverChanged()
    {
        lock (_tickLock)
        {
            _saverPaused = false;
            _desktopMode = -1;
            if (!_config.DesktopSaver && ActiveGame == null) _acpi.SetPerformanceMode(_config.PerformanceMode);
        }
    }

    private void UpdateDesktopSaver()
    {
        if (!_config.DesktopSaver || _saverPaused) { _desktopMode = -1; return; }
        // GPU work counts too (e.g. a local AI model: busy GPU, idle CPU): Balanced gives it the stronger fan curve.
        int load = Math.Max(LastCpuLoad, LastGpu?.LoadPct ?? 0);
        _desktopBusySeconds = load >= DesktopBusyPct ? _desktopBusySeconds + 1 : 0;
        _desktopQuietSeconds = load < DesktopQuietPct ? _desktopQuietSeconds + 1 : 0;

        int want = _desktopMode;
        if (_desktopMode == -1) want = AsusAcpi.ModeSilent;
        else if (_desktopMode == AsusAcpi.ModeSilent && _desktopBusySeconds >= DesktopBusySec) want = AsusAcpi.ModeBalanced;
        else if (_desktopMode == AsusAcpi.ModeBalanced && _desktopQuietSeconds >= DesktopQuietSec) want = AsusAcpi.ModeSilent;
        if (want == _desktopMode) return;

        _acpi.SetPerformanceMode(want);
        string why = _desktopMode == -1 ? "no game running" : want == AsusAcpi.ModeBalanced ? "sustained heavy work" : "work finished";
        if (_desktopMode != -1 || _lastDesktopEventMode != want) AddEvent("info", $"Desktop saver: {ModeName(want)} ({why})");
        Log.Write($"Desktop saver -> {ModeName(want)} ({why}, CPU {LastCpuLoad}%, GPU {LastGpu?.LoadPct ?? 0}%)");
        _lastDesktopEventMode = want;
        _desktopMode = want;
        _desktopBusySeconds = _desktopQuietSeconds = 0;
    }
    private int _lastDesktopEventMode = -1;

    private void EnterGame(string game)
    {
        ActiveGame = game;
        _modeBeforeGame = _config.PerformanceMode;
        if (LastTelemetry != null)
        {
            _originalTctlLimit = (int)Math.Round(LastTelemetry.TctlLimit);
            _origStapmW = (int)Math.Round(LastTelemetry.StapmLimit);
            _origSlowW = (int)Math.Round(LastTelemetry.SlowLimit);
            _origFastW = (int)Math.Round(LastTelemetry.FastLimit);
        }
        _capW = null;
        _wallSeconds = _headroomSeconds = _loadedSeconds = 0;
        if (_origSlowW <= 0) _origStapmW = _origSlowW = _origFastW = 150;
        _ceilingW = _learner.Ceiling(game);
        _triggerW = _learner.CeilingTrigger(game);
        _lastCeilingLearned = DateTime.MinValue;
        _ceilingShortSeconds = 0;
        _collapseSeconds = 0;
        _recentPowerW.Clear();
        int? perfStart = _learner.BeginSession(game, Math.Min(_origSlowW - 1, _ceilingW ?? int.MaxValue), _config.MinPowerCapW); // top probe ≈ uncapped
        if (_ceilingW is int cw && cw < _origSlowW) _smu.SetPowerLimits(cw, cw, (int)(cw * 1.1));
        _learnedStartCap = _config.SteadyClocks ? perfStart : null;
        _smu.SetTctlLimit(_config.GameTempTarget);
        _appliedTctl = _config.GameTempTarget;
        _highLoadSeconds = _lowLoadSeconds = _hotSeconds = _coolSeconds = _throttleSeconds = 0;
        _tightSeconds = _comfySeconds = _noFpsSeconds = _maxedSeconds = _recoverSeconds = _stableBudgetSeconds = 0;
        _onTargetSeconds = _probeFloorW = 0;
        _loadHistory.Clear();
        _lowFpsSeconds = 0;
        _spareFromW = null;
        _capFloorW = 0;
        _noCutsUntil = DateTime.MinValue;
        ResetPowerSearch();
        _probeFloorUntil = DateTime.MinValue;
        _lastStepWasProbe = false;
        _peakClockMhz = 0;
        _coolingBoost = false;
        _quietFans = false;
        _quietOkSeconds = _quietHotSeconds = 0;
        _quietRetryAt = DateTime.MinValue;
        _currentMode = -1;
        _fpsAvg = _fpsLow = null;
        OpenCsv(game);

        // Start efficient: from the budget learned for this game, or from full power and work down.
        _strategy = Strategy.Efficient;
        // Start at full power (within any throttle ceiling), not at the learned budget: PoE2 on 2026-12-19 started at a
        // learned 90 W, was under target 93 % of the time there, and needed 3.5 minutes of tests to get up to 110 W.
        // No power is cut in the first 5 minutes anyway; then the first step down may jump straight to the learned
        // budget, and is kept only if the frames hold.
        int? learnedBudget = _learner.EfficientStart(game);
        _learnedStartW = learnedBudget;
        _budgetW = MaxBudgetW;
        ApplyBudget(_budgetW);
        Log.Write($"Game mode: {game} started -> efficient, budget {_budgetW} W, Tctl target {_config.GameTempTarget}°C");
        AddEvent("action", learnedBudget != null
            ? $"{game} detected: starting at full power ({_budgetW} W), aiming for {_config.TargetFps}+ fps; {learnedBudget} W was enough last time and will be tested after 5 minutes"
            : $"{game} detected: aiming for {_config.TargetFps}+ fps with as little power as possible");
        _phase = Phase.GameIdle;
    }

    private void LeaveGame(string reason)
    {
        RemoveUndervolt();
        bool hadCeiling = _ceilingW != null;
        _ceilingW = null; // so the original limits come back
        RemovePowerCap(null);
        if (hadCeiling && _origSlowW > 0) _smu.SetPowerLimits(_origStapmW, _origSlowW, _origFastW);
        if (_strategy == Strategy.Efficient && _stableBudgetSeconds >= 30) _learner.RecordEfficient(_budgetW);
        _learner.EndSession();
        _strategy = Strategy.None;
        _gamePid = 0;
        _fpsAvg = _fpsLow = null;
        _lastFgFps = _lastFgLow = null;
        _smu.SetTctlLimit(_originalTctlLimit);
        // Re-selecting the mode also restores the firmware's default fan curves.
        // With the desktop saver on, go straight to Silent (the saver takes over on the next tick).
        _saverPaused = false;
        if (_config.DesktopSaver) { _acpi.SetPerformanceMode(AsusAcpi.ModeSilent); _desktopMode = AsusAcpi.ModeSilent; _lastDesktopEventMode = -1; }
        else _acpi.SetPerformanceMode(_modeBeforeGame >= 0 ? _modeBeforeGame : _config.PerformanceMode);
        _coolingBoost = false;
        _quietFans = false;
        _csv?.Dispose();
        _csv = null;
        Log.Write($"Game mode: {reason} -> restored mode {_modeBeforeGame}, Tctl {_originalTctlLimit}°C");
        AddEvent("info", $"{reason}: settings restored, undervolt back to {_config.SafeUndervolt}");
        ActiveGame = null;
        _phase = Phase.Waiting;
    }

    private bool ApplyGameUndervolt(string why)
    {
        if (_config.GameUndervolt >= 0) return false;
        File.WriteAllText(MarkerPath, $"{_config.GameUndervolt} {DateTime.Now:o}");
        if (_smu.SetCurveOptimizerAll(_config.GameUndervolt) != 1)
        {
            File.Delete(MarkerPath);
            return false;
        }
        _uvAppliedAt = DateTime.Now;
        _appliedUv = _config.GameUndervolt;
        _phase = Phase.GameUndervolted;
        AddEvent("good", $"Undervolt {_appliedUv} applied ({why})");
        return true;
    }

    private void UpdateUndervoltGate()
    {
        // Entering needs 10 CONSECUTIVE seconds at >= 60 %; any dip below 60 % restarts the count.
        _highLoadSeconds = LastCpuLoad >= EnterLoadPct ? _highLoadSeconds + 1 : 0;
        _lowLoadSeconds = LastCpuLoad < ExitLoadPct ? _lowLoadSeconds + 1 : 0;

        if (_phase == Phase.GameUndervolted && (_strategy != Strategy.Performance || !_gameForeground))
        {
            // Back to a light game, or tabbed out: the deep offset comes off at once.
            RemoveUndervolt();
            _phase = Phase.GameIdle;
            AddEvent("info", "Undervolt paused: only used while a CPU-bound game keeps every core busy");
            return;
        }
        if (_phase == Phase.GameIdle && _highLoadSeconds >= EnterSeconds && _strategy == Strategy.Performance && _gameForeground)
        {
            ApplyGameUndervolt("CPU under load");
        }
        else if (_phase == Phase.GameUndervolted)
        {
            if (_lowLoadSeconds >= ExitSeconds)
            {
                RemoveUndervolt();
                _phase = Phase.GameIdle;
                AddEvent("info", "CPU idle: undervolt paused to protect against idle crashes");
            }
            else if (DateTime.Now.Second % 15 == 0 && WheaErrorsSince(_uvAppliedAt))
            {
                RemoveUndervolt();
                _config.GameUndervolt = Math.Min(0, _config.GameUndervolt + 5);
                _config.Save();
                CrashGuardMessage = $"CPU hardware errors were logged under the undervolt. Game undervolt reduced to {_config.GameUndervolt}.";
                Log.Write("CRASH GUARD: WHEA errors -> " + CrashGuardMessage);
                AddEvent("warn", CrashGuardMessage);
                _phase = Phase.GameIdle;
            }
        }
    }

    /// <summary>
    /// Pushes values changed in the UI while a game runs. A new undervolt is only sent while the
    /// undervolt is already on, i.e. while the CPU is under load, so a deeper value never
    /// reaches the CPU at idle; setting it to 0 removes it at once.
    /// </summary>
    private void ApplyLiveChanges()
    {
        int target = _config.GameTempTarget;
        if (target != _appliedTctl && _smu.SetTctlLimit(target) == 1)
        {
            _appliedTctl = target;
            AddEvent("action", $"CPU limit now {target}°C");
        }

        // ASUS firmware re-applies its own Turbo limits during play (seen in a BF6 session: 95 -> 93 °C).
        // Compare the CPU's actual limit with ours and put ours back.
        var t = LastTelemetry;
        if (t != null && _appliedTctl > 0 && Math.Abs(t.TctlLimit - _appliedTctl) >= 1 && (DateTime.Now - _lastReassert).TotalSeconds >= 3)
        {
            _lastReassert = DateTime.Now;
            _smu.SetTctlLimit(_appliedTctl);
            if ((DateTime.Now - _lastReassertEvent).TotalSeconds >= 60)
            {
                _lastReassertEvent = DateTime.Now;
                AddEvent("action", $"Firmware reset the CPU limit to {t.TctlLimit:F0}°C: put it back to {_appliedTctl}°C");
            }
        }

        int uv = _config.GameUndervolt;
        if (_phase == Phase.GameUndervolted && uv != _appliedUv)
        {
            if (uv >= 0)
            {
                RemoveUndervolt();
                _phase = Phase.GameIdle;
                AddEvent("action", "Game undervolt set to 0: removed");
            }
            else if (_smu.SetCurveOptimizerAll(uv) == 1)
            {
                File.WriteAllText(MarkerPath, $"{uv} {DateTime.Now:o}");
                _appliedUv = uv;
                AddEvent("action", $"Undervolt now {uv}");
            }
        }
    }

    private void RemoveUndervolt()
    {
        if (_phase == Phase.GameUndervolted || File.Exists(MarkerPath))
        {
            _smu.SetCurveOptimizerAll(_config.SafeUndervolt);
            try { File.Delete(MarkerPath); } catch { }
        }
    }

    /// <summary>Fans first: switch to the aggressive curve when the CPU is within 3 °C of the target.</summary>
    private void UpdateCooling()
    {
        var t = LastTelemetry;
        if (t == null) return;
        if (t.TctlValue >= _appliedTctl - 3) { _hotSeconds++; _coolSeconds = 0; }
        else if (t.TctlValue < _appliedTctl - 12) { _coolSeconds++; _hotSeconds = 0; }

        if (!_coolingBoost && (_hotSeconds >= 3 || t.ThermalLimited))
        {
            BoostFans($"CPU at {t.TctlValue:F0}°C");
        }
        else if (_coolingBoost && (_coolSeconds >= 60 || !_config.FanBoost))
        {
            _acpi.SetPerformanceMode(_currentMode >= 0 ? _currentMode : AsusAcpi.ModeTurbo); // restores the mode's default curve
            _coolingBoost = false;
            AddEvent("info", _config.FanBoost ? $"Cooled to {t.TctlValue:F0}°C: fans back to the normal curve" : "Fan boost turned off: fans back to the normal curve");
        }
        UpdateQuietFans(t);
    }

    /// <summary>
    /// Quiet fans: in Turbo with plenty of headroom (CPU 12 °C under its limit, GPU 10 °C under its hot mark, for 30 s),
    /// use <see cref="QuietCurve"/> instead of the firmware's flat-out Turbo curve. Hands back to the firmware curve
    /// when the CPU gets within 4 °C of its limit or the GPU within 5 °C of hot, and waits 3 minutes before trying again.
    /// </summary>
    private void UpdateQuietFans(RyzenSmu.Telemetry t)
    {
        float? gpu = LastGpu?.TempC;
        bool turbo = _currentMode == AsusAcpi.ModeTurbo;
        bool guardFree = Guard == GuardState.Normal;   // the heat guard's own curve wins
        bool allowed = _config.QuietFans && turbo && !_coolingBoost && guardFree;
        bool cpuHot = t.TctlValue >= _appliedTctl - QuietExitMarginC || t.ThermalLimited;
        bool gpuHot = gpu is float g && g >= _config.GpuHotC - QuietGpuExitMarginC;

        if (_quietFans)
        {
            _quietHotSeconds = cpuHot || gpuHot ? _quietHotSeconds + 1 : 0;
            if (!allowed || _quietHotSeconds >= QuietExitSeconds)
            {
                string why = !allowed ? (_coolingBoost ? "fan boost" : !guardFree ? "heat guard" : !_config.QuietFans ? "turned off" : "left Turbo")
                    : cpuHot ? $"CPU at {t.TctlValue:F0}°C" : $"GPU at {gpu:F0}°C";
                StopQuietFans(why, restoreCurve: turbo && !_coolingBoost && guardFree);
                if (allowed) _quietRetryAt = DateTime.Now.AddSeconds(QuietRetrySeconds);
            }
            else if (_currentMode == AsusAcpi.ModeTurbo && (DateTime.Now - _quietCurveAt).TotalSeconds >= QuietReassertSeconds)
            {
                _acpi.SetFanCurves(QuietCurve);   // a mode switch elsewhere resets the curve: put it back regularly
                _quietCurveAt = DateTime.Now;
            }
            return;
        }

        bool cool = t.TctlValue < _appliedTctl - QuietEnterMarginC && (gpu is not float g2 || g2 < _config.GpuHotC - QuietGpuEnterMarginC);
        _quietOkSeconds = allowed && cool ? _quietOkSeconds + 1 : 0;
        if (_quietOkSeconds >= QuietEnterSeconds && DateTime.Now >= _quietRetryAt)
        {
            _acpi.SetFanCurves(QuietCurve);
            _quietFans = true;
            _quietCurveAt = DateTime.Now;
            _quietHotSeconds = 0;
            AddEvent("action", $"Quiet fans: CPU {t.TctlValue:F0}°C{(gpu is float g3 ? $", GPU {g3:F0}°C" : "")}, plenty of headroom");
        }
    }

    private void StopQuietFans(string why, bool restoreCurve)
    {
        if (!_quietFans) return;
        _quietFans = false;
        _quietOkSeconds = _quietHotSeconds = 0;
        if (restoreCurve) _acpi.SetPerformanceMode(_currentMode >= 0 ? _currentMode : AsusAcpi.ModeTurbo); // restores the firmware curve
        AddEvent("info", $"Quiet fans off ({why}): fans back to the normal curve");
    }

    // ---------- Efficiency: hold the FPS target with the least power ----------

    private int MaxBudgetW => Math.Max(Math.Min(_origSlowW, _ceilingW ?? int.MaxValue), 60);

    // ---------- hard-throttle guard ----------
    // 2026-11-24, Call of Duty: one second after the CPU reached ~115 W (95 °C, Turbo, no D-Helper cap) the
    // firmware forced it to 399 MHz at 100 % load for ~90 s (power fell to 13 W, temperature 95 -> 74 °C in 1 s):
    // an emergency throttle (PROCHOT), most likely the laptop's total power (CPU + GPU) exceeding what it allows.
    // Nothing can shorten it once it fires, so the guard prevents the next one: it remembers a per-game power
    // ceiling 15 % under the peak that triggered it and never lets the CPU above that in that game again.
    private int? _ceilingW;
    private int _collapseSeconds;
    private readonly Queue<double> _recentPowerW = new();
    private const int CollapseMhz = 1000, CollapseLoadPct = 50, MinCeilingW = 60;

    private bool Collapsed => _collapseSeconds > 0;

    // 2026-12-18, BF6: one throttle was learned twice. A single 0 MHz sensor reading mid-throttle ended the
    // "collapse", the next 399 MHz reading started a new one, and the ceiling was cut again from the same peak
    // (105 W -> 90 W -> 76 W). The game then ran at 76 W, 2.3 GHz, ~77 °C and ~33 fps for the rest of the session.
    // So: a 0 MHz reading is "no reading", one throttle episode teaches one ceiling, and a ceiling that holds the
    // game under its FPS target with thermal headroom is raised again in small steps.
    private DateTime _lastCeilingLearned = DateTime.MinValue;
    private int? _triggerW;                 // lowest peak that set off a throttle in this game
    private int _ceilingShortSeconds;
    private const int ThrottleEpisodeSeconds = 180, CeilingRaiseWaitSeconds = 300, CeilingRaiseEverySeconds = 60, CeilingStepW = 5;

    // 2026-12-31, Kingdom Come: a 120-145 fps menu got the budget cut from 110 to 38 W without a single measurement.
    // In the game itself, at 51 W, the CPU fell to 0.4-1 GHz (~10 fps, 58-70 °C) and stayed there for 11 minutes:
    // that looks like a firmware throttle, so every controller and Lag held still and waited for the firmware to let
    // go, but it was our own cap. Picking Turbo by hand brought it back to 3.8 GHz in 5 s. The two are easy to tell
    // apart: power sits right at our cap here, and falls far below it in a firmware throttle (42 W under a 97 W cap).
    private int? _spareFromW;               // budget before the current run of "plenty of fps" cuts
    private int _capFloorW;                 // our own cap choked the CPU near here: not this low again this session
    private DateTime _noCutsUntil = DateTime.MinValue;
    private const double SpareFloor = 0.6;  // "plenty of fps" alone may cut to 60 % of full power, no further
    private const int NoCutsAfterChokeSeconds = 600;

    private int CutFloorW => Math.Min(MaxBudgetW, Math.Max(_config.MinPowerCapW, _capFloorW));
    private int SpareFloorW => Math.Max(CutFloorW, (int)(MaxBudgetW * SpareFloor));

    /// <summary>The CPU is crawling under load, is not hot, and uses exactly what our own cap allows: the cap is the cause.</summary>
    private bool ChokedByOwnCap(RyzenSmu.Telemetry? t) =>
        t != null && _capW is int c && LastCpuLoad >= CollapseLoadPct && _clockMhz > 0 && _clockMhz < CollapseMhz
        && t.SlowValue >= c * 0.95 && t.FastValue >= c * 0.9 && t.TctlValue < _appliedTctl - 5;

    /// <summary>Our cap choked the CPU: full power at once, no cuts for 10 minutes, and never that low again this session.</summary>
    private void ReleaseOwnCap(string why)
    {
        int from = _capW ?? _budgetW;
        _collapseSeconds = 0;
        _step = null;
        _perfTrial = null;
        _spareFromW = null;
        _lastStepWasProbe = false;
        _capFloorW = Math.Max(_capFloorW, (int)(from * 1.3));
        _noCutsUntil = DateTime.Now.AddSeconds(NoCutsAfterChokeSeconds);
        if (_nextDownTry < _noCutsUntil) _nextDownTry = _noCutsUntil;
        // The throttle ceiling itself was the cap: it was learned too low. Back up to a safe margin under its trigger.
        if (_ceilingW is int cw && cw <= from)
        {
            int raised = Math.Max(cw, Math.Min(_origSlowW, _triggerW is int tw ? (int)(tw * 0.9) : _origSlowW));
            _ceilingW = raised;
            _learner.RaiseCeiling(raised, Math.Min(_origSlowW - 1, raised));
        }
        if (_strategy == Strategy.Efficient) ApplyBudget(MaxBudgetW);
        else RemovePowerCap(null);
        AddEvent("action", $"D-Helper's own {from} W cap was choking the CPU ({_clockMhz / 1000.0:F1} GHz, {why}): back to full power");
        Log.Write($"OWN CAP CHOKE: {_clockMhz} MHz at {LastCpuLoad}% load under our {from} W cap ({why}) -> full power, no cuts below {_capFloorW} W this session");
    }

    private void UpdateHardThrottleGuard()
    {
        var t = LastTelemetry;
        if (_clockMhz <= 0) return;         // no clock reading this second: neither the start nor the end of a throttle
        bool collapsed = LastCpuLoad >= CollapseLoadPct && _clockMhz < CollapseMhz;
        _collapseSeconds = collapsed ? _collapseSeconds + 1 : 0;
        if (!collapsed && t != null)
        {
            _recentPowerW.Enqueue(Math.Max(t.FastValue, t.StapmValue));
            while (_recentPowerW.Count > 10) _recentPowerW.Dequeue();
        }
        if (_collapseSeconds >= 2 && !GuardHolding && _strategy != Strategy.Manual && ChokedByOwnCap(t))
        {
            ReleaseOwnCap("not a firmware throttle");
            return;
        }
        if (_collapseSeconds != 2) return;

        double peak = _recentPowerW.Count > 0 ? _recentPowerW.Max() : 0;
        if ((DateTime.Now - _lastCeilingLearned).TotalSeconds < ThrottleEpisodeSeconds)
        {
            Log.Write($"Hard throttle at {_clockMhz} MHz again within {ThrottleEpisodeSeconds} s: same episode, ceiling stays {_ceilingW} W");
            return;
        }
        if (peak < MinCeilingW / 0.85)
        {
            // Not after high power: some other cause (e.g. charger unplugged). Log it, nothing to learn.
            AddEvent("warn", $"CPU forced down to {_clockMhz / 1000.0:F1} GHz by the laptop at {LastCpuLoad}% load (not from power: peak was {peak:F0} W)");
            Log.Write($"Hard throttle at {_clockMhz} MHz, load {LastCpuLoad}%, recent peak {peak:F0} W - no ceiling learned");
            return;
        }
        // 85 % of this peak, or the existing ceiling if that is already lower. Never 85 % of the old ceiling.
        int ceiling = Math.Max(MinCeilingW, Math.Min((int)(peak * 0.85), _ceilingW ?? int.MaxValue));
        _ceilingW = ceiling;
        _triggerW = Math.Min((int)peak, _triggerW ?? int.MaxValue);
        _lastCeilingLearned = DateTime.Now;
        _ceilingShortSeconds = 0;
        _step = null;   // a power test running into a throttle measured nothing useful
        _perfTrial = null;
        _learner.RecordCeiling(ceiling, _triggerW);
        if (_strategy == Strategy.Efficient) { if (_budgetW > ceiling) ApplyBudget(ceiling); }
        else if (_capW == null || _capW > ceiling) ApplyPowerCap(ceiling, "firmware emergency throttle");
        AddEvent("warn", $"Firmware emergency throttle: CPU forced to {_clockMhz / 1000.0:F1} GHz right after drawing {peak:F0} W. " +
            $"{ActiveGame} is now kept at {ceiling} W or less for now. The firmware releases the CPU by itself after about a minute.");
        Log.Write($"HARD THROTTLE: {_clockMhz} MHz at {LastCpuLoad}% load after {peak:F0} W peak -> ceiling {ceiling} W for {ActiveGame}");
    }

    /// <summary>
    /// A ceiling must not cost the FPS target when the CPU has thermal headroom. If FPS is under the target while
    /// the CPU sits at the ceiling and is not hot, the ceiling goes up 5 W per minute after 5 quiet minutes, up to
    /// 90 % of the lowest peak that set off a throttle (or the firmware's own limit if that is unknown).
    /// </summary>
    private void UpdateCeilingRecovery()
    {
        var t = LastTelemetry;
        if (_ceilingW is not int cw || t == null || !_gameForeground || _fpsAvg is not double fps || _fpsLow is not double low) { _ceilingShortSeconds = 0; return; }
        int target = _config.TargetFps;
        int limit = Math.Min(_origSlowW, _triggerW is int tw ? (int)(tw * 0.9) : _origSlowW);
        bool shortOfTarget = fps >= target * 0.5 && (fps < target * 0.97 || low < target * 0.85);
        bool atCeiling = t.SlowValue >= cw - 3;
        bool headroom = t.TctlValue < _appliedTctl - 3;
        bool quiet = (DateTime.Now - _lastCeilingLearned).TotalSeconds >= CeilingRaiseWaitSeconds;
        // In efficient mode, only when the last measured step up still bought frames (else the ceiling isn't what holds FPS back).
        if (_strategy == Strategy.Efficient && (!_lastUpGained || _step != null)) { _ceilingShortSeconds = 0; return; }
        _ceilingShortSeconds = shortOfTarget && atCeiling && headroom && quiet && cw < limit ? _ceilingShortSeconds + 1 : 0;
        if (_ceilingShortSeconds < CeilingRaiseEverySeconds) return;
        _ceilingShortSeconds = 0;

        int raised = Math.Min(limit, cw + CeilingStepW);
        _ceilingW = raised;
        _learner.RaiseCeiling(raised, Math.Min(_origSlowW - 1, raised));
        if (_strategy == Strategy.Efficient) ApplyBudget(Math.Min(MaxBudgetW, _budgetW + CeilingStepW));
        else if (_capW == null) _smu.SetPowerLimits(raised, raised, (int)(raised * 1.1));
        AddEvent("good", $"{ActiveGame} at {fps:F0} fps (1% low {low:F0}) is held back by the throttle ceiling at {t.TctlValue:F0}°C: ceiling raised to {raised} W");
        Log.Write($"Ceiling raised {cw} -> {raised} W for {ActiveGame} ({fps:F0} fps, {t.TctlValue:F0}°C, limit {limit} W)");
    }

    /// <summary>Firmware may rewrite power limits (mode changes): keep the CPU under the ceiling when uncapped.</summary>
    private void ReassertCeiling()
    {
        var t = LastTelemetry;
        if (t == null || _capW != null || _ceilingW is not int cw) return;
        if (t.SlowLimit > cw + 2 && (DateTime.Now - _lastCapReassert).TotalSeconds >= 3)
        {
            _lastCapReassert = DateTime.Now;
            _smu.SetPowerLimits(cw, cw, (int)(cw * 1.1));
        }
    }

    private static int ModeForBudget(int watts) =>
        watts <= 45 ? AsusAcpi.ModeSilent : watts <= 85 ? AsusAcpi.ModeBalanced : AsusAcpi.ModeTurbo;

    /// <summary>One number drives everything: the performance mode (and with it the fan curve) and the CPU power cap.</summary>
    private void ApplyBudget(int watts)
    {
        watts = Math.Clamp(watts, _config.MinPowerCapW, MaxBudgetW);
        int mode = ModeForBudget(watts);
        if (mode != _currentMode)
        {
            _acpi.SetPerformanceMode(mode);   // also restores that mode's quieter/louder default fan curve
            _currentMode = mode;
            _coolingBoost = false;
        }
        if (watts >= MaxBudgetW)
        {
            if (_capW != null) { _smu.SetPowerLimits(_origStapmW, _origSlowW, _origFastW); _capW = null; }
        }
        else
        {
            _smu.SetPowerLimits(watts, watts, (int)(watts * 1.1));
            _capW = watts;
        }
        if (watts != _budgetW) _atBudget.Clear();   // the baseline belongs to the old budget
        _budgetW = watts;
        _lastBudgetChange = DateTime.Now;
    }

    // GPU-bound = GPU busy (>= 90 % over the last 10 s) while the CPU isn't (< 60 %). Only used to explain a lag report.
    // It must not steer power: a GPU-bound rule that blocked steps up and forced steps down (2026-12-25) held Kingdom
    // Come at 75-89 W although 88 -> 99 W had measurably bought frames (48 -> 56 fps, GPU 98 % busy). Budget steps also
    // switch the performance mode, which sets the GPU's power, so only a measurement can tell.
    private readonly Queue<(int Gpu, int Cpu)> _loadHistory = new();
    private const int GpuBoundGpuPct = 90, GpuBoundCpuPct = 60, GpuBoundWindow = 10;
    private double GpuLoadAvg => _loadHistory.Count == 0 ? 0 : _loadHistory.Average(x => x.Gpu);
    private bool GpuBound => _loadHistory.Count >= GpuBoundWindow / 2
        && GpuLoadAvg >= GpuBoundGpuPct && _loadHistory.Average(x => x.Cpu) < GpuBoundCpuPct;

    private DateTime _foregroundSince = DateTime.MinValue;
    private const int ForegroundSettleSeconds = 4;

    private void TrackLoads()
    {
        if (!_gameForeground || LastGpu == null) return;
        _loadHistory.Enqueue((LastGpu.LoadPct, LastCpuLoad));
        while (_loadHistory.Count > GpuBoundWindow) _loadHistory.Dequeue();
    }

    private void SampleFps()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint fg);
        bool wasForeground = _gameForeground;
        _gameForeground = _gamePid > 0 && fg == (uint)_gamePid;
        if (_gameForeground && !wasForeground && _gamePid > 0)
        {
            _fps.Reset(_gamePid); // drop background frames
            _foregroundSince = DateTime.Now;
        }
        var s = _gamePid > 0 ? _fps.Get(_gamePid) : null;
        _fpsAvg = s?.Fps;
        _fpsLow = s?.Low;
        if (_gameForeground && s != null) { _lastFgFps = s.Value.Fps; _lastFgLow = s.Value.Low; _lastFgTime = DateTime.Now; }
    }

    private void UpdateEfficiency()
    {
        var t = LastTelemetry;
        int target = _config.TargetFps;
        if (!_gameForeground || (DateTime.Now - _foregroundSince).TotalSeconds < ForegroundSettleSeconds)
        {
            // Tabbed out: the game's own background frame limiter says nothing about performance. Hold, also for the
            // first seconds back (the FPS average restarts from a few frames), and stop a running test's clock.
            _tightSeconds = _comfySeconds = _maxedSeconds = 0;
            if (_step != null) _step.Started = _step.Started.AddSeconds(1);
            return;
        }
        if (_fpsAvg is not double fps || _fpsLow is not double low)
        {
            // Not presenting right now (menu pause, alt-tab) - hold. If we never see frames, fall back.
            if (++_noFpsSeconds >= 20) SwitchToPerformance(_fps.IsRunning
                ? "its frame rate can't be measured"
                : "its frame rate can't be measured (FPS monitor " + _fps.Status + ")");
            return;
        }
        _noFpsSeconds = 0;

        // On target = what the player asked for. A game with a frame cap at the target (PoE2 at 60, 2026-12-17)
        // can never exceed it, so "tight" must not demand headroom above the target: with the old fps < 66 rule
        // it was always tight, went to Turbo at full power and kept the fans at 6300 rpm all session.
        bool onTarget = fps >= target * 0.97 && low >= target * 0.85;
        bool tight = !onTarget;
        bool comfy = fps > target * 1.30 && low >= target * 0.95;
        // Loading screens and cut scenes draw a handful of frames whatever the power: not a sign of struggling.
        // But only for 30 s: DOOM ran at ~23 fps for minutes (2026-12-25) and "loading" froze every correction.
        _lowFpsSeconds = fps < target * 0.5 ? _lowFpsSeconds + 1 : 0;
        // Menus are the opposite: Kingdom Come's draws 1100+ fps. Neither says anything about power, so neither is measured.
        bool loading = (fps < target * 0.5 && _lowFpsSeconds < 30) || fps > target * 4;
        _tightSeconds = tight ? _tightSeconds + 1 : 0;
        _comfySeconds = comfy ? _comfySeconds + 1 : 0;
        _onTargetSeconds = onTarget ? _onTargetSeconds + 1 : 0;
        double since = (DateTime.Now - _lastBudgetChange).TotalSeconds;
        bool atWall = t != null && t.TctlValue >= _appliedTctl - 1 && LastCpuLoad >= GamingLoadPct;
        _wallSeconds = atWall ? _wallSeconds + 1 : 0;

        // The spare frames that got the budget cut are gone (a menu or intro ended, the game began): undo the whole run of
        // cuts at once. Deliberately before the "loading" rule: giving power back is harmless.
        if (_spareFromW is int spare)
        {
            if (_budgetW >= spare) _spareFromW = null;
            else if (_tightSeconds >= 2 && _step == null)
            {
                int cut = _budgetW;
                _spareFromW = null;
                _lastStepWasProbe = false;
                ApplyBudget(spare);
                BudgetEvent("action", $"FPS fell to {fps:F0} (1% low {low:F0}) at {cut} W: back to {_budgetW} W");
                Log.Write($"Spare-fps cuts undone: {fps:F1} fps, low {low:F1} at {cut} W -> {_budgetW} W");
                return;
            }
            // A minute on target without frames to spare: this budget has proven itself in the game.
            else if (onTarget && !comfy && since >= 60) _spareFromW = null;
        }
        bool mayCut = !loading && DateTime.Now >= _noCutsUntil;

        // Samples at the current budget once it has settled: the baseline for the next measured power step.
        if (since >= SettleSeconds && !loading && _step == null)
        {
            _atBudget.Add((fps, low));
            if (_atBudget.Count > 15) _atBudget.RemoveAt(0);
        }

        // Max performance (no budget, undervolt, steady clocks) is only a candidate at the temperature limit, or at
        // full power when the last measured step up still bought frames, and even then it is tried and measured
        // first (A/B/A): it is kept only if it gives more frames. At full power with no gain from the last step,
        // more power buys nothing: stay efficient.
        if (tight && !loading && _step == null && (atWall || (_budgetW >= MaxBudgetW && _lastUpGained)))
        {
            if (++_maxedSeconds >= 10 && DateTime.Now >= _perfNoGainUntil && _atBudget.Count >= 5)
            {
                StartPerfTrial(atWall
                    ? $"under {target} fps at the CPU's {_appliedTctl}°C limit"
                    : $"under {target} fps at full power");
                return;
            }
        }

        if (_step != null)
        {
            if (since >= SettleSeconds) EvaluateStep(fps, low, loading);
        }
        else if (_lastStepWasProbe && tight && !loading && _tightSeconds >= 2)
        {
            // An on-target probe cost frames: undo it at once instead of waiting for a measured step up, and keep
            // away from that budget for 5 minutes. (20:57 in PoE2: a probe to 93 W left the 1% low at 32 for a minute.)
            _lastStepWasProbe = false;
            _probeFloorW = _budgetW;
            _probeFloorUntil = DateTime.Now.AddMinutes(5);
            ApplyBudget(_probeFromW);
            BudgetEvent("action", $"{_probeFloorW} W cost frames (1% low {low:F0}): back to {_budgetW} W");
        }
        else if (atWall && !tight && !loading && _wallSeconds >= 3 && since >= 3 && _budgetW > SpareFloorW)
        {
            // At the temperature limit with frames to spare: a little less power gives steadier frames.
            if (comfy) _spareFromW ??= _budgetW;
            ApplyBudget(Math.Max(SpareFloorW, (int)(_budgetW * 0.94)));
            BudgetEvent("action", $"CPU at its {_appliedTctl}°C limit: power trimmed to {_budgetW} W for steadier frames");
        }
        else if (tight && !loading && _tightSeconds >= 3 && since >= SettleSeconds)
        {
            PowerSearch(fps, low, target, atWall);   // at the temperature limit only a step down can be worth testing
        }
        else if (comfy && mayCut && _comfySeconds >= 5 && since >= 4 && _budgetW > SpareFloorW)
        {
            // Many frames can also mean a menu, so this stops at 60 % of full power; below that only the slow probes go on.
            _lastStepWasProbe = false;
            _spareFromW ??= _budgetW;
            ApplyBudget(Math.Max(SpareFloorW, (int)(_budgetW * 0.92)));
            BudgetEvent("good", $"{fps:F0} fps is plenty: power lowered to {_budgetW} W ({ModeName(_currentMode)})");
        }
        else if (onTarget && mayCut && low >= target * 0.9 && _onTargetSeconds >= 60 && since >= 60 && _budgetW > CutFloorW)
        {
            // Holding the target with margin for a minute (e.g. at a frame cap): try a little less power, and with it a
            // quieter mode and fan curve. If FPS drops, it is undone at once and that budget is avoided for 5 minutes.
            int next = Math.Max(CutFloorW, (int)(_budgetW * 0.95));
            bool floorActive = DateTime.Now < _probeFloorUntil && next <= _probeFloorW;
            if (!floorActive && next < _budgetW)
            {
                _lastStepWasProbe = true;
                _probeFromW = _budgetW;
                ApplyBudget(next);
                BudgetEvent("good", $"Holding {target} fps: trying {_budgetW} W ({ModeName(_currentMode)}) for less heat and fan noise");
            }
        }

        if (!tight) _maxedSeconds = 0;
        // Remember the budget that holds the target, or, when the target is out of reach, the one past which
        // more power stopped buying frames: the next session starts there.
        if ((onTarget && !comfy) || (tight && _step == null && KneeHolds))
        {
            if (++_stableBudgetSeconds % 60 == 0) _learner.RecordEfficient(_budgetW);
        }

        // Firmware can rewrite power limits (e.g. after a mode change): keep our budget in place.
        if (t != null && _capW is int c && Math.Abs(t.SlowLimit - c) > 2 && (DateTime.Now - _lastCapReassert).TotalSeconds >= 3)
        {
            _lastCapReassert = DateTime.Now;
            _smu.SetPowerLimits(c, c, (int)(c * 1.1));
        }
    }

    // ---------- power search: the most FPS for the least power when the target is out of reach ----------
    // The old rule raised power 20 % every 2 s while under the target and then went to full Turbo with fan boost,
    // without ever checking that the watts bought frames. BF6 (GPU-bound, ~90 % GPU load) ran 100-119 W for the
    // same ~50 fps it got at 80-99 W. Now every step is an experiment: change the budget, measure FPS for 10 s,
    // keep the step only if it paid (up: +3 % FPS or +5 % 1% low; down: lost at most 2 % / 3 %), else undo it.
    // The budget where more stopped paying (the knee) is held for 1 minute, then tested again, since scenes change.
    private sealed class PowerStep
    {
        public int FromW, ToW;
        public double BaseFps, BaseLow;
        public DateTime Started = DateTime.Now;
        public readonly List<(double Fps, double Low)> Samples = new();     // at the new budget (B)
        public readonly List<(double Fps, double Low)> Recheck = new();     // back at the old budget (A again)
        public bool Rechecking;
        public bool Up => ToW > FromW;
    }
    private PowerStep? _step;
    private readonly List<(double Fps, double Low)> _atBudget = new();
    private int? _kneeW;
    private DateTime _kneeUntil = DateTime.MinValue, _nextDownTry = DateTime.MinValue;
    private bool _lastUpGained = true;   // until measured, assume power helps (the old behaviour)
    // A/B/A: FPS drifts with the action (in BF6 fights two 10 s windows at the same power differ by 3 %+ a third
    // of the time), so B is compared with the old budget measured both before and after it. Thresholds checked
    // against Dec 2026 BF6/PoE2 session logs: wrongly keeping a useless step 3-15 % of the time, and each verdict
    // is re-tested after 3 minutes anyway.
    // Lag first (2026-12-18, PoE2 capped at 60): a test that adds power costs no frames, one that removes power
    // does. The first tuning (keep up only at +12 % lows, keep down at up to -10 % lows, retry up after 3 min)
    // ratcheted down 98 -> 88 -> 83 W, where the 1% lows sat under target 100 % of the time for 5-6 minutes,
    // vs 27-33 % at 95-104 W. So: retry up after 1 minute on easy evidence, try down every 5 minutes on strict.
    private const int SettleSeconds = 3, MeasureSeconds = 8, StepTimeoutSeconds = 60, KneeHoldSeconds = 60, DownTrySeconds = 300;
    private const double MaxPlausibleRatio = 1.5;
    // A jump this big from B alone is far above the scene noise: keep it without re-measuring A (quick start).
    private const double ClearGain = 0.10, ClearLowGain = 0.20;
    private const double UpKeepGain = 0.03, UpKeepLowGain = 0.05, DownMaxLoss = 0.02, DownMaxLowLoss = 0.03;

    private int? _learnedStartW;
    private int _lowFpsSeconds;

    private bool KneeHolds => _kneeW is int k && DateTime.Now < _kneeUntil && _budgetW >= k;

    private void ResetPowerSearch()
    {
        _step = null;
        _atBudget.Clear();
        _kneeW = null;
        _kneeUntil = DateTime.MinValue;
        _nextDownTry = DateTime.Now.AddSeconds(DownTrySeconds);   // no cuts in the first minutes of a session
        _lastUpGained = true;
        _perfTrial = null;
        _perfNoGainUntil = DateTime.MinValue;
    }

    private void PowerSearch(double fps, double low, int target, bool atWall)
    {
        if (_atBudget.Count < 5) return;   // no settled baseline at this budget yet
        double baseFps = _atBudget.Average(x => x.Fps), baseLow = _atBudget.Average(x => x.Low);

        if (_budgetW < MaxBudgetW && !KneeHolds && !atWall)
        {
            // If an on-target probe just went below what the game needs, keep away from that budget for a while.
            if (_lastStepWasProbe)
            {
                _probeFloorW = _budgetW;
                _probeFloorUntil = DateTime.Now.AddMinutes(5);
            }
            _lastStepWasProbe = false;
            // Far under the target: bigger steps, so the search gets there quickly.
            double factor = baseFps < target * 0.8 ? 1.15 : 1.10;
            StartStep(Math.Min(MaxBudgetW, (int)(_budgetW * factor) + 3), baseFps, baseLow,
                $"FPS {baseFps:F0} (1% low {baseLow:F0}) under {target}: testing whether more power helps");
        }
        else if (DateTime.Now >= _nextDownTry && _budgetW > CutFloorW)
        {
            // At the knee or at full power and still short: check whether less power gives the same frames.
            // The first step down may go straight to what was enough last session; after that, 10 % at a time.
            int down = Math.Max(CutFloorW, (int)(_budgetW * 0.90));
            if (_learnedStartW is int ls && ls < down) { down = Math.Max(CutFloorW, ls); _learnedStartW = null; }
            StartStep(down, baseFps, baseLow, $"FPS {baseFps:F0} at {_budgetW} W: testing whether {down} W gives the same");
        }
    }

    private void StartStep(int toW, double baseFps, double baseLow, string why)
    {
        int from = _budgetW;
        if (toW == from) return;
        _step = new PowerStep { FromW = from, ToW = toW, BaseFps = baseFps, BaseLow = baseLow };
        ApplyBudget(toW);
        if (_budgetW == from) { _step = null; return; }
        _step.ToW = _budgetW;
        Log.Write($"Power step {from} -> {_budgetW} W: {why}");
    }

    private void EvaluateStep(double fps, double low, bool loading)
    {
        var st = _step!;
        var into = st.Rechecking ? st.Recheck : st.Samples;
        if (!loading) into.Add((fps, low));
        if (into.Count < MeasureSeconds)
        {
            if ((DateTime.Now - st.Started).TotalSeconds > StepTimeoutSeconds)
            {
                // Loading screens or tabbing out kept us from measuring: no conclusion, back to where we were.
                _step = null;
                ApplyBudget(st.FromW);
                Log.Write($"Power step {st.FromW} -> {st.ToW} W abandoned: not enough frames to measure");
            }
            return;
        }
        double f = st.Samples.Average(x => x.Fps), l = st.Samples.Average(x => x.Low);
        // At a frame cap FPS can't rise, only the 1% lows can: a big jump there is just as clear.
        bool clearGain = st.Up && ((f - st.BaseFps) / Math.Max(1, st.BaseFps) >= ClearGain || (l - st.BaseLow) / Math.Max(1, st.BaseLow) >= ClearLowGain);
        if (!st.Rechecking && !clearGain)
        {
            // B measured: go back to A and measure it again, so drift in the scene cancels out.
            st.Rechecking = true;
            ApplyBudget(st.FromW);
            return;
        }

        if (st.Rechecking)
        {
            st.BaseFps = (st.BaseFps + st.Recheck.Average(x => x.Fps)) / 2;
            st.BaseLow = (st.BaseLow + st.Recheck.Average(x => x.Low)) / 2;
        }
        // A 10-25 % power step can't change FPS by half: a menu or loading screen got into the measurement. (Kingdom Come,
        // 2026-12-26: "43 -> 301 fps" at 75 W was kept and left the game at 34 fps.) No conclusion: undo the step.
        if (f > st.BaseFps * MaxPlausibleRatio)
        {
            _step = null;
            ApplyBudget(st.FromW);
            _atBudget.Clear();
            if (!st.Up) _nextDownTry = DateTime.Now.AddSeconds(DownTrySeconds);
            Log.Write($"Power step {st.FromW} -> {st.ToW} W discarded: fps {st.BaseFps:F1} -> {f:F1} is a scene change, not power");
            return;
        }
        double gain = (f - st.BaseFps) / Math.Max(1, st.BaseFps), lowGain = (l - st.BaseLow) / Math.Max(1, st.BaseLow);
        _step = null;
        // A step that paid is (re)applied; otherwise the old budget stays, and its fresh samples are the baseline.
        bool keep = clearGain || (st.Up ? gain >= UpKeepGain || lowGain >= UpKeepLowGain : -gain <= DownMaxLoss && -lowGain <= DownMaxLowLoss);
        ApplyBudget(keep ? st.ToW : st.FromW);
        _atBudget.Clear(); _atBudget.AddRange(keep || !st.Rechecking ? st.Samples : st.Recheck);

        if (st.Up)
        {
            if (keep)
            {
                _lastUpGained = true;
                _kneeW = null;
                BudgetEvent("action", $"{st.FromW} -> {st.ToW} W bought frames ({st.BaseFps:F0} -> {f:F0} fps): keeping {st.ToW} W");
            }
            else
            {
                _lastUpGained = false;
                _kneeW = st.FromW;
                _kneeUntil = DateTime.Now.AddSeconds(KneeHoldSeconds);
                _nextDownTry = DateTime.Now.AddSeconds(DownTrySeconds);
                _maxedSeconds = 0;
                BudgetEvent("good", $"{st.ToW} W gave {f:F0} fps vs {st.BaseFps:F0} at {st.FromW} W: more power doesn't help, staying at {st.FromW} W ({ModeName(_currentMode)})");
            }
            Log.Write($"Power step up {st.FromW} -> {st.ToW} W: fps {st.BaseFps:F1} -> {f:F1}, low {st.BaseLow:F1} -> {l:F1} -> {(_budgetW == st.ToW ? "kept" : "undone")}");
        }
        else
        {
            bool sameFrames = keep;
            if (sameFrames)
            {
                _kneeW = st.ToW;
                _kneeUntil = DateTime.Now.AddSeconds(KneeHoldSeconds);
                _nextDownTry = DateTime.Now.AddSeconds(DownTrySeconds);
                BudgetEvent("good", $"{st.ToW} W gives the same {f:F0} fps as {st.FromW} W: saving {st.FromW - st.ToW} W ({ModeName(_currentMode)})");
            }
            else
            {
                _kneeW = st.FromW;
                _kneeUntil = DateTime.Now.AddSeconds(KneeHoldSeconds);
                _nextDownTry = DateTime.Now.AddSeconds(DownTrySeconds);
            }
            Log.Write($"Power step down {st.FromW} -> {st.ToW} W: fps {st.BaseFps:F1} -> {f:F1}, low {st.BaseLow:F1} -> {l:F1} -> {(sameFrames ? "kept" : "undone")}");
        }
    }

    // ---------- max-performance trial ----------
    // Max performance used to switch on after 30 s under the target at the temperature limit and then usually stayed
    // all session (BF6 rarely gets back above 58 fps with good lows), whether or not it bought frames. Now it is
    // tried like any power step: baseline in efficient mode (A), max performance once the undervolt is on (B), efficient
    // again (A), kept only if B beat the A average by +3 % FPS or +5 % 1% low (or +10 % FPS at once). If not, it is
    // re-tried after 2 minutes, since scenes change. Trying it costs no frames: A is where the game was anyway.
    private sealed class PerfTrial
    {
        public int FromBudgetW;
        public double BaseFps, BaseLow;
        public bool Rechecking;
        public DateTime PhaseStarted = DateTime.Now;
        public readonly List<(double Fps, double Low)> B = new(), A2 = new();
    }
    private PerfTrial? _perfTrial;
    private DateTime _perfNoGainUntil = DateTime.MinValue;
    private const int PerfWarmupMaxSeconds = 15, PerfRetrySeconds = 120;

    private void StartPerfTrial(string why)
    {
        _perfTrial = new PerfTrial
        {
            FromBudgetW = _budgetW,
            BaseFps = _atBudget.Average(x => x.Fps),
            BaseLow = _atBudget.Average(x => x.Low),
        };
        _maxedSeconds = 0;
        SwitchToPerformance(why, trial: true);
        Log.Write($"Max-performance trial: {why}, baseline {_perfTrial.BaseFps:F1} fps / low {_perfTrial.BaseLow:F1} at {_budgetW} W");
    }

    private void UpdatePerfTrial()
    {
        var tr = _perfTrial!;
        double phase = (DateTime.Now - tr.PhaseStarted).TotalSeconds;
        bool measurable = _gameForeground && _fpsAvg is double fps0 && fps0 >= _config.TargetFps * 0.5 && _fpsLow != null;
        if (phase > 60)
        {
            // Loading screens or tabbing out: no conclusion. Back to efficient, try again later.
            _perfTrial = null;
            if (_strategy == Strategy.Performance) ReturnToEfficient(tr.FromBudgetW);
            _perfNoGainUntil = DateTime.Now.AddSeconds(60);
            Log.Write("Max-performance trial abandoned: not enough frames to measure");
            return;
        }

        if (!tr.Rechecking)
        {
            // Let max performance take full effect: the undervolt needs 10 s of heavy load.
            bool warm = phase >= SettleSeconds && (_phase == Phase.GameUndervolted || phase >= PerfWarmupMaxSeconds);
            if (warm && measurable) tr.B.Add((_fpsAvg!.Value, _fpsLow!.Value));
            if (tr.B.Count < MeasureSeconds) return;
            double fb = tr.B.Average(x => x.Fps);
            if ((fb - tr.BaseFps) / Math.Max(1, tr.BaseFps) >= ClearGain) { FinishPerfTrial(keep: true, fb, tr.B.Average(x => x.Low)); return; }
            tr.Rechecking = true;
            tr.PhaseStarted = DateTime.Now;
            ReturnToEfficient(tr.FromBudgetW);
            return;
        }

        if (phase >= SettleSeconds && measurable) tr.A2.Add((_fpsAvg!.Value, _fpsLow!.Value));
        if (tr.A2.Count < MeasureSeconds) return;
        tr.BaseFps = (tr.BaseFps + tr.A2.Average(x => x.Fps)) / 2;
        tr.BaseLow = (tr.BaseLow + tr.A2.Average(x => x.Low)) / 2;
        double f = tr.B.Average(x => x.Fps), l = tr.B.Average(x => x.Low);
        bool keep = (f - tr.BaseFps) / Math.Max(1, tr.BaseFps) >= UpKeepGain || (l - tr.BaseLow) / Math.Max(1, tr.BaseLow) >= UpKeepLowGain;
        FinishPerfTrial(keep, f, l);
    }

    private void FinishPerfTrial(bool keep, double f, double l)
    {
        var tr = _perfTrial!;
        _perfTrial = null;
        Log.Write($"Max-performance trial: fps {tr.BaseFps:F1} -> {f:F1}, low {tr.BaseLow:F1} -> {l:F1} -> {(keep ? "kept" : "not worth it")}");
        if (keep)
        {
            if (_strategy != Strategy.Performance) SwitchToPerformance("it gave more frames", trial: true);
            AddEvent("warn", $"{ActiveGame}: max performance gave more frames ({tr.BaseFps:F0} -> {f:F0} fps, 1% low {tr.BaseLow:F0} -> {l:F0}). Keeping Turbo, undervolt and steady clocks.");
        }
        else
        {
            if (_strategy == Strategy.Performance) ReturnToEfficient(tr.FromBudgetW);
            _perfNoGainUntil = DateTime.Now.AddSeconds(PerfRetrySeconds);
            _atBudget.Clear(); _atBudget.AddRange(tr.A2);
            AddEvent("good", $"{ActiveGame}: max performance gave {f:F0} fps vs {tr.BaseFps:F0} without it: staying at {_budgetW} W ({ModeName(_currentMode)}), trying again in 2 minutes");
        }
    }

    /// <summary>Back to the efficient controller at the given budget, without the "frames to spare" event.</summary>
    private void ReturnToEfficient(int budgetW)
    {
        _strategy = Strategy.Efficient;
        _tightSeconds = _comfySeconds = _maxedSeconds = _onTargetSeconds = _recoverSeconds = 0;
        _lastStepWasProbe = false;
        _step = null;
        ApplyBudget(budgetW);
        if (_currentMode != ModeForBudget(_budgetW)) { _acpi.SetPerformanceMode(ModeForBudget(_budgetW)); _currentMode = ModeForBudget(_budgetW); _coolingBoost = false; }
        if (_budgetW >= MaxBudgetW && _capW != null) RemovePowerCap(null);
    }

    private void SwitchToPerformance(string why, bool trial = false)
    {
        _strategy = Strategy.Performance;
        if (_currentMode != AsusAcpi.ModeTurbo) { _acpi.SetPerformanceMode(AsusAcpi.ModeTurbo); _currentMode = AsusAcpi.ModeTurbo; _coolingBoost = false; }
        if (_capW != null) RemovePowerCap(null);
        _recoverSeconds = 0;
        if (trial) BudgetEvent("action", $"{ActiveGame}: {why}. Testing whether max performance gives more frames.");
        else AddEvent("warn", $"{ActiveGame}: {why}. Max performance: Turbo, undervolt, fans and steady clocks.");
    }

    /// <summary>
    /// In max performance, go back to saving power once the game holds its target. (It used to need 1.5x the
    /// target, which a game capped at the target never reaches, so it stayed in Turbo for good.) If the game
    /// really needs full power, the efficient controller simply settles at the maximum budget.
    /// </summary>
    private void CheckEfficiencyReturn()
    {
        int target = _config.TargetFps;
        bool spare = _gameForeground && _fpsAvg is double f && _fpsLow is double l && f >= target * 0.97 && l >= target * 0.9;
        _recoverSeconds = spare ? _recoverSeconds + 1 : 0;
        if (_recoverSeconds < 30) return;
        _strategy = Strategy.Efficient;
        _tightSeconds = _comfySeconds = _maxedSeconds = _onTargetSeconds = 0;
        _lastStepWasProbe = false;
        ResetPowerSearch();
        ApplyBudget(_capW ?? MaxBudgetW);
        AddEvent("good", $"{ActiveGame} has frames to spare ({_fpsAvg:F0} fps): back to saving power");
    }

    private void BudgetEvent(string kind, string text)
    {
        if ((DateTime.Now - _lastBudgetEvent).TotalSeconds < 20) return; // keep the timeline readable
        _lastBudgetEvent = DateTime.Now;
        AddEvent(kind, text);
    }

    private static string ModeName(int mode) => mode switch
    {
        AsusAcpi.ModeSilent => "Silent", AsusAcpi.ModeBalanced => "Balanced", AsusAcpi.ModeTurbo => "Turbo", _ => "-",
    };

    private string EfficientStatus() =>
        $"Efficient · {ModeName(_currentMode)} · {_budgetW} W budget · target {_config.TargetFps}+ fps";

    // ---------- automatic game detection ----------

    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "explorer", "msedge", "msedgewebview2", "chrome", "firefox", "opera", "brave", "vivaldi", "iexplore",
        "Discord", "Teams", "ms-teams", "slack", "Zoom", "Code", "devenv", "rider64", "Claude", "DHelper",
        "ApplicationFrameHost", "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost", "LockApp",
        "obs64", "steamwebhelper", "EpicGamesLauncher", "Battle.net", "EADesktop", "Spotify", "vlc", "mpc-hc64",
        "PotPlayerMini64", "Microsoft.Photos", "Photos", "WINWORD", "EXCEL", "POWERPNT", "OUTLOOK", "Acrobat", "mstsc",
        // Full-screen overlays: Snipping Tool's capture overlay drew 20+ fps over the whole screen and became a
        // "game" that kept Turbo on while it sat in the background (2026-12-25).
        "SnippingTool", "ScreenClippingHost", "ScreenSketch", "Taskmgr", "ShareX", "Greenshot", "Lightshot",
        "GameBar", "XboxGameBarWidgets", "Magnify", "PowerToys", "PowerToys.MeasureTool", "PowerToys.ColorPickerUI",
    };

    /// <summary>Windows' own programs (under the Windows folder) are never games.</summary>
    private static bool IsWindowsProgram(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            string? path = p.MainModule?.FileName;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return path != null && win.Length > 0 && path.StartsWith(win + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// A game is the foreground app that covers its screen and keeps presenting frames (>= 20 fps for 10 s), and isn't one of Windows' own programs.
    /// Once found it stays the game until it exits, so alt-tabbing doesn't end the session.
    /// Names in the optional GameExecutables setting are always treated as games.
    /// </summary>
    private string? DetectGame()
    {
        if (_gamePid > 0)
        {
            try { using var p = Process.GetProcessById(_gamePid); if (!p.HasExited) return ActiveGame; } catch { }
            _gamePid = 0;
            return null;
        }

        // Games from the optional list, and every game D-Helper has managed before (remembered in learning.json),
        // are recognised as soon as their process runs - no need to be in front first.
        foreach (var name in _config.GameExecutables.Concat(_learner.KnownGames).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (NotGames.Contains(Path.GetFileNameWithoutExtension(name.Trim()))) continue;
            string bare = Path.GetFileNameWithoutExtension(name.Trim());
            if (bare.Length == 0) continue;
            var procs = Process.GetProcessesByName(bare);
            try
            {
                if (procs.Length > 0)
                {
                    _gamePid = procs.OrderByDescending(p => _fps.Get(p.Id)?.Fps ?? 0).First().Id;
                    return bare + ".exe";
                }
            }
            finally { foreach (var p in procs) p.Dispose(); }
        }

        IntPtr hwnd = GetForegroundWindow();
        GetWindowThreadProcessId(hwnd, out uint fgPid);
        int pid = (int)fgPid;
        string? procName = null;
        try { using var p = Process.GetProcessById(pid); procName = p.ProcessName; } catch { }
        bool looksLikeGame = procName != null && pid != Environment.ProcessId && !NotGames.Contains(procName)
            && (_fps.Get(pid)?.Fps ?? 0) >= 20 && CoversScreen(hwnd);

        if (!looksLikeGame) { _candidatePid = 0; _candidateSeconds = 0; return null; }
        if (pid != _candidatePid)
        {
            if (IsWindowsProgram(pid)) { _candidatePid = 0; _candidateSeconds = 0; return null; }
            _candidatePid = pid;
            _candidateSeconds = 0;
        }
        // 10 s of frames (was 5): short full-screen moments like a capture overlay don't count.
        if (++_candidateSeconds < 10) return null;
        _gamePid = pid;
        return procName + ".exe";
    }

    private static bool CoversScreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out RECT w)) return false;
        IntPtr mon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(mon, ref mi)) return false;
        long screen = (long)(mi.rcMonitor.Right - mi.rcMonitor.Left) * (mi.rcMonitor.Bottom - mi.rcMonitor.Top);
        long ix = Math.Max(0, Math.Min(w.Right, mi.rcMonitor.Right) - Math.Max(w.Left, mi.rcMonitor.Left));
        long iy = Math.Max(0, Math.Min(w.Bottom, mi.rcMonitor.Bottom) - Math.Max(w.Top, mi.rcMonitor.Top));
        return screen > 0 && ix * iy >= screen * 0.95;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    /// <summary>
    /// Steady clocks. Running flat out into the temperature limit makes the CPU bounce (boost, hit the wall,
    /// hard throttle, recover), which shows up as stutter. Once the fans are already boosted, a lower power cap
    /// gives a slightly lower but steady clock just under the limit. The cap is lowered ~6 % every 3 s while the
    /// CPU sits at the wall, and raised ~5 % after 10 s with 5 °C of headroom, until it is gone again.
    /// </summary>
    private void UpdatePowerCap()
    {
        var t = LastTelemetry;
        if (t == null) return;
        if (!_config.SteadyClocks)
        {
            if (_capW != null) RemovePowerCap("Steady clocks turned off");
            return;
        }
        // Max performance with a measurable frame rate means the game is struggling: every watt is frames.
        // (BF6, CPU-bound: capped at 93 W ran ~40-50 fps vs ~55-61 fps uncapped.) Caps are only a fallback
        // for games whose frame rate can't be measured.
        if (_fpsAvg != null)
        {
            if (_capW != null) RemovePowerCap("frame rate is measurable and every watt counts");
            return;
        }

        bool loaded = LastCpuLoad >= GamingLoadPct;
        bool atWall = t.TctlValue >= _appliedTctl - 1 && loaded;
        bool headroom = t.TctlValue <= _appliedTctl - 5;
        _wallSeconds = atWall ? _wallSeconds + 1 : 0;
        _headroomSeconds = headroom ? _headroomSeconds + 1 : 0;
        _loadedSeconds = loaded ? _loadedSeconds + 1 : 0;
        double sinceChange = (DateTime.Now - _lastCapChange).TotalSeconds;
        bool learning = _learner.Status.Length > 0 && _capW != null;

        // Known game: when the CPU first hits the wall, jump straight to the cap learned in earlier sessions
        // instead of stepping down from full power. Never cap before that: below the limit, power = frames.
        if (_capW == null && _learnedStartCap is int start && atWall && _wallSeconds >= 3)
        {
            _learnedStartCap = null;
            ApplyPowerCap(start, "learned from earlier sessions");
            return;
        }

        // While the learner is searching it owns the cap; the thermal steps below only act as a safety net
        // (8 s stuck at the wall instead of 3 s) and hand the new cap back to the learner.
        if (atWall && _coolingBoost && _wallSeconds >= (learning ? 8 : 3) && sinceChange >= 3)
        {
            int current = _capW ?? (int)Math.Floor(t.SlowValue);
            int next = Math.Max(_config.MinPowerCapW, current - Math.Max(3, (int)(current * 0.06)));
            if (next < current)
            {
                ApplyPowerCap(next, $"CPU at its {_appliedTctl}°C wall");
                if (learning) _learner.Rebase(next);
            }
        }
        else if (_capW is int capNow && _headroomSeconds >= 10 && sinceChange >= 5)
        {
            // Headroom always wins, also over the learner: 5 °C+ under the limit means the cap is costing frames.
            int next = capNow + Math.Max(5, (int)(capNow * 0.10));
            if (next >= _origSlowW || next > t.SlowValue + 25) RemovePowerCap($"headroom at {t.TctlValue:F0}°C");
            else
            {
                ApplyPowerCap(next, $"headroom at {t.TctlValue:F0}°C");
                if (learning) _learner.Rebase(next);
            }
        }
        else if (learning)
        {
            // Score caps by what the player feels: FPS when it can be measured (scaled so 1 fps ≈ 30 "MHz"
            // against the learner's 25-point noise band), otherwise the effective CPU clock.
            int score = _fpsAvg is double f ? (int)(f * 30) : _clockMhz;
            if (!_gameForeground) loaded = false; // background seconds don't count in the comparison
            var step = _learner.Tick(_capW, score, t.TctlValue, loaded, atWall);
            if (_learner.LastDecision is string d) { AddEvent("good", d); _learner.LastDecision = null; }
            if (step is (int capW, string why) && capW != _capW)
                ApplyPowerCap(capW, $"learning: {why}");
            else if (_capW is int c && Math.Abs(t.SlowLimit - c) > 2 && (DateTime.Now - _lastCapReassert).TotalSeconds >= 3)
            {
                _lastCapReassert = DateTime.Now;
                _smu.SetPowerLimits(c, c, (int)(c * 1.1));
            }
        }
        else if (_capW is int c && Math.Abs(t.SlowLimit - c) > 2 && (DateTime.Now - _lastCapReassert).TotalSeconds >= 3)
        {
            _lastCapReassert = DateTime.Now; // firmware reset it: put our cap back silently
            _smu.SetPowerLimits(c, c, (int)(c * 1.1));
        }
    }

    private void ApplyPowerCap(int watts, string why)
    {
        bool raising = _capW is int old && watts > old;
        _smu.SetPowerLimits(watts, watts, (int)(watts * 1.1));
        _capW = watts;
        _lastCapChange = DateTime.Now;
        _wallSeconds = _headroomSeconds = 0;
        AddEvent(raising ? "good" : "action", raising ? $"Power cap raised to {watts} W ({why})" : $"Steady clocks: power capped to {watts} W ({why})");
    }

    private void RemovePowerCap(string? why)
    {
        if (_capW == null) return;
        if (_ceilingW is int cw && cw < _origSlowW) _smu.SetPowerLimits(cw, cw, (int)(cw * 1.1)); // uncapped = up to the ceiling
        else if (_origSlowW > 0) _smu.SetPowerLimits(_origStapmW, _origSlowW, _origFastW);
        _capW = null;
        _lastCapChange = DateTime.Now;
        if (why != null) AddEvent("good", $"Power cap removed ({why})");
    }

    /// <summary>
    /// "Lag!" from the hotkey or the dashboard. Records what the CPU was doing and, if the CPU was the
    /// limiting factor, reacts more aggressively right away. Returns a one-line verdict.
    /// </summary>
    public string ReportLag()
    {
        string verdict;
        lock (_tickLock)
        {
            _lagCount++;
            _lagMark = true;
            _learner.RecordLag(_capW);
            var t = LastTelemetry;
            bool gaming = _phase is Phase.GameIdle or Phase.GameUndervolted;
            bool atWall = t != null && t.TctlValue >= (_appliedTctl > 0 ? _appliedTctl : t.TctlLimit) - 2;
            // Our own cap makes the SMU report "power limited": that is not a reason to cap harder.
            bool ownCapHolding = _capW != null && !atWall;
            bool collapsed = LastCpuLoad >= CollapseLoadPct && _clockMhz > 0 && _clockMhz < CollapseMhz;
            bool cpuLimited = collapsed || atWall || _clockDrop || ((t?.PowerLimited ?? false) && !ownCapHolding);
            string facts = t == null
                ? $"load {LastCpuLoad}%, {_clockMhz / 1000.0:F2} GHz, no sensor reading"
                : $"{t.TctlValue:F0}°C (limit {t.TctlLimit:F0}), {_clockMhz / 1000.0:F2} GHz, load {LastCpuLoad}%" + (_capW is int cap ? $", cap {cap} W" : "");

            if (gaming && _strategy != Strategy.Manual && !GuardHolding && ChokedByOwnCap(t))
            {
                verdict = $"CPU was choked by D-Helper's own power cap ({facts}). Responding: back to full power.";
                ReleaseOwnCap("lag reported");
            }
            else if (gaming && collapsed)
            {
                // Firmware emergency throttle: the guard has (or will in a second) set a ceiling. Don't touch caps.
                verdict = $"CPU forced down to {_clockMhz / 1000.0:F1} GHz by the laptop's firmware ({facts}). That's the stutter, not the GPU. " +
                    (_ceilingW is int cw ? $"{ActiveGame} is now kept at {cw} W or less so it doesn't happen again. " : "") +
                    "The firmware releases the CPU by itself after about a minute.";
            }
            else if (gaming && _strategy == Strategy.Efficient)
            {
                // Test a clear step up, measured like any other power step. A running test of LESS power is likely the
                // cause of the lag: drop it first. Its baseline, or the last settled one, is what more power has to beat;
                // the current reading may be the game's background limiter (the button is on the dashboard).
                _comfySeconds = 0;
                double bf = _lastFgFps ?? 0, bl = _lastFgLow ?? 0;
                if (_atBudget.Count >= 3) { bf = _atBudget.Average(x => x.Fps); bl = _atBudget.Average(x => x.Low); }
                string head = (_lastFgFps is double lf ? $"{lf:F0} fps in game, " : "") + facts;
                string gpuNote = GpuBound ? $" The GPU is {GpuLoadAvg:F0}% busy, so lighter graphics settings would help most." : "";
                if (_step is { Up: false } down)
                {
                    bf = down.BaseFps; bl = down.BaseLow;
                    _step = null;
                    ApplyBudget(down.FromW);
                    Log.Write($"Power step {down.FromW} -> {down.ToW} W cancelled: lag reported");
                }
                _nextDownTry = _noCutsUntil = DateTime.Now.AddSeconds(2 * DownTrySeconds);   // no cuts for a while after a lag report
                if (_step != null || _perfTrial != null)
                    verdict = $"{head}. A test of more power is already running.{gpuNote}";
                else if (_budgetW < MaxBudgetW)
                {
                    StartStep(Math.Min(MaxBudgetW, (int)(_budgetW * 1.25) + 5), bf, bl, "lag reported");
                    verdict = $"{head}. Responding: power raised to {_budgetW} W ({ModeName(_currentMode)}), kept if it buys frames.{gpuNote}";
                }
                else
                    verdict = $"{head}. Already at full power ({_budgetW} W).{gpuNote}";
            }
            else if (gaming && ownCapHolding && LastCpuLoad >= GamingLoadPct)
            {
                // Cool CPU held back by our own cap: the cap is the problem. Give the power back.
                RemovePowerCap(null);
                verdict = $"CPU was held back by D-Helper's own power cap ({facts}) with temperature to spare. Responding: cap removed.";
            }
            else if (gaming && cpuLimited)
            {
                BoostFans("lag reported");
                if (_config.SteadyClocks && t != null && _strategy != Strategy.Manual)
                {
                    int current = _capW ?? (int)Math.Floor(t.SlowValue);
                    int next = Math.Max(_config.MinPowerCapW, current - Math.Max(5, (int)(current * 0.12)));
                    if (next < current) ApplyPowerCap(next, "lag reported");
                }
                verdict = $"CPU was at its limit ({facts}). Responding: fans maxed, steadier power cap.";
            }
            else if (gaming && t == null)
                verdict = $"Couldn't read the CPU sensors at that moment ({facts}). Recorded; D-Helper can't tell whether the CPU was the cause.";
            else if (gaming)
                verdict = $"CPU wasn't limited ({facts}). The stutter likely came from the GPU, network or the game itself.";
            else
                verdict = $"No game detected ({facts}). D-Helper picks up fullscreen games that are drawing frames after about 5 seconds.";

            AddEvent("warn", "Lag reported: " + verdict);
            try
            {
                string path = Path.Combine(AppConfig.Folder, "lag-reports.csv");
                bool header = !File.Exists(path);
                using var w = new StreamWriter(path, append: true);
                if (header) w.WriteLine("time,game,cpu_load,clock_mhz,tctl,tctl_limit,slow_w,power_cap_w,undervolt_on,cooling_boost,cpu_limited");
                w.WriteLine(string.Join(",", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), ActiveGame ?? "", LastCpuLoad, _clockMhz,
                    t?.TctlValue.ToString("F1") ?? "", t?.TctlLimit.ToString("F0") ?? "", t?.SlowValue.ToString("F1") ?? "",
                    _capW?.ToString() ?? "", _phase == Phase.GameUndervolted ? 1 : 0, _coolingBoost ? 1 : 0, cpuLimited ? 1 : 0));
            }
            catch { }
        }
        Log.Write("LAG: " + verdict);
        Changed?.Invoke();
        return verdict;
    }

    private void BoostFans(string why)
    {
        if (_coolingBoost || !_config.FanBoost) return; // opt-in: otherwise fans follow the mode's own curve
        _quietFans = false;   // the boost curve replaces the quiet one
        _acpi.SetFanCurves(BoostCurve);
        _coolingBoost = true;
        AddEvent("action", $"Fans boosted ({why})");
    }

    /// <summary>Decides the headline status and, while gaming, fixes throttling automatically.</summary>
    private void AssessHealth()
    {
        var t = LastTelemetry;
        bool loaded = LastCpuLoad >= GamingLoadPct;
        bool thermal = t?.ThermalLimited == true && loaded;
        // Our own steady-clocks cap is deliberate, so neither it nor the lower clock it gives counts as throttling.
        bool power = t?.PowerLimited == true && loaded && _capW == null;
        _clockDrop = loaded && _peakClockMhz > 0 && _clockMhz > 0 && _clockMhz < _peakClockMhz * 0.85 && (_capW == null || thermal);
        bool gaming = _phase is Phase.GameIdle or Phase.GameUndervolted;
        bool throttling = thermal || power || _clockDrop;
        var advice = new List<Advice>();

        _throttleSeconds = throttling ? _throttleSeconds + 1 : 0;

        if (gaming && throttling)
        {
            // Automatic mitigation, in order of effectiveness.
            // (No instant undervolt here any more: that applied -40 at light, bursty load and crashed Windows.)
            if (thermal || _clockDrop) BoostFans("throttling detected");
        }

        if (gaming && Collapsed)
        {
            SetHealth(Health.Throttling, "Firmware emergency throttle",
                $"The laptop forced the CPU down to {_clockMhz / 1000.0:F1} GHz at {LastCpuLoad}% load. It releases it by itself after about a minute; " +
                (_ceilingW is int cw ? $"D-Helper now keeps {ActiveGame} at {cw} W or less so it doesn't happen again." : "D-Helper is recording it."));
            lock (_events) _advice = advice;
            return;
        }

        if (gaming && !_gameForeground && _fpsAvg != null)
        {
            SetHealth(Health.Idle, "Game in background",
                $"{ActiveGame} isn't the active window, so its frame rate isn't counted. D-Helper keeps the current settings until you're back.");
            lock (_events) _advice = advice;
            return;
        }

        // In a game with a measurable frame rate, FPS is what the player feels, so it decides the headline.
        if (gaming && _fpsAvg is double fps)
        {
            int target = _config.TargetFps;
            double low = _fpsLow ?? fps;
            bool onTarget = fps >= target * 0.97 && low >= target * 0.8;
            string watts = t != null ? $"{t.SlowValue:F0} W" : $"{_budgetW} W";
            if (_strategy == Strategy.Manual)
            {
                SetHealth(onTarget ? Health.Optimal : Health.Watch, $"{ModeName(_currentMode)} (your pick)",
                    $"{fps:F0} fps (1% low {low:F0}), target {target}+, using {watts}. D-Helper leaves the mode to you until {ActiveGame} closes." +
                    (onTarget ? "" : " Pick a faster mode for more frames."));
            }
            else if (onTarget && _strategy == Strategy.Efficient)
            {
                string saving = _origSlowW > 0 && t != null && _origSlowW - t.SlowValue >= 5 ? $", {_origSlowW - t.SlowValue:F0} W below full power" : "";
                SetHealth(Health.Optimal, "Efficient",
                    $"{fps:F0} fps (1% low {low:F0}), target {target}+. Using {watts} in {ModeName(_currentMode)}{saving}: no more power or fan than the game needs.");
            }
            else if (onTarget)
            {
                SetHealth(Health.Optimal, _capW != null ? "Steady speed" : "Full speed",
                    $"{fps:F0} fps (1% low {low:F0}). This game needs max performance to stay above {target}.");
            }
            else if (_perfTrial != null)
            {
                SetHealth(Health.Watch, "Testing power",
                    $"{fps:F0} fps (1% low {low:F0}), under your {target} fps target: measuring whether max performance (undervolt, no power budget) gives more frames than {_perfTrial.FromBudgetW} W in efficient mode.");
            }
            else if (_strategy == Strategy.Efficient)
            {
                SetHealth(Health.Watch, _step != null ? "Testing power" : KneeHolds ? "Best for the power" : "Adding power",
                    _step != null
                        ? $"{fps:F0} fps (1% low {low:F0}), under your {target} fps target: measuring whether {_step.ToW} W gives more frames than {_step.FromW} W."
                        : KneeHolds
                            ? $"{fps:F0} fps (1% low {low:F0}) at {watts}: more power didn't raise FPS here, so D-Helper stays at {_budgetW} W ({ModeName(_currentMode)}). The GPU or the game is the limit; lower graphics settings to get closer to {target}."
                            : $"{fps:F0} fps (1% low {low:F0}) is under your {target} fps target: adding power step by step and checking each step pays.");
            }
            else
            {
                SetHealth(Health.Throttling, $"Below {target} fps",
                    $"{fps:F0} fps (1% low {low:F0}) at full power. " + (thermal
                        ? $"The CPU is at its {t!.TctlLimit:F0}°C limit."
                        : "The CPU isn't limited, so the GPU or the game itself is the bottleneck."));
                if (_throttleSeconds >= 15 && thermal && _config.GameTempTarget < 100)
                    advice.Add(new Advice("raise-limit", $"Raise the CPU limit from {_config.GameTempTarget}°C to 100°C for a few hundred MHz more.", "Raise to 100°C"));
                if (thermal) advice.Add(new Advice("airflow", "Lift the back of the laptop or use a cooling pad: the fans are already at maximum.", null));
                advice.Add(new Advice("settings", "Lower the game's heaviest graphics settings (shadows, volumetrics, ray tracing) or its resolution scale.", null));
            }
            lock (_events) _advice = advice;
            return;
        }

        if (!loaded && !gaming)
        {
            SetHealth(Health.Idle, "Cool and quiet", $"CPU {LastCpuLoad}% busy. Nothing to fix.");
        }
        else if (!throttling)
        {
            string uv = _phase == Phase.GameUndervolted ? $" Undervolt {_appliedUv} is keeping temperatures down." : "";
            string cap = _capW is int w ? $" Steady clocks: power held at {w} W so the CPU stays just under its limit instead of bouncing off it." : "";
            SetHealth(Health.Optimal, _capW != null ? "Steady speed" : "Full speed", $"CPU at {_clockMhz / 1000.0:F2} GHz, no limits hit.{uv}{cap}");
        }
        else
        {
            string cause = thermal ? $"CPU reached its {t!.TctlLimit:F0}°C limit and is slowing itself down"
                : power ? $"CPU hit its {t!.SlowLimit:F0} W power limit"
                : $"CPU clock fell to {_clockMhz / 1000.0:F2} GHz from {_peakClockMhz / 1000.0:F2} GHz";

            if (gaming && _phase == Phase.GameUndervolted && _coolingBoost)
                SetHealth(_throttleSeconds >= 15 ? Health.Throttling : Health.Watch,
                    _throttleSeconds >= 15 ? "Throttling" : "Fixing it",
                    $"{cause}. Undervolt {_appliedUv} and max fans are already on.");
            else if (gaming)
                SetHealth(Health.Watch, "Fixing it", $"{cause}. Applying undervolt and fan boost now.");
            else
                SetHealth(Health.Throttling, "Throttling", $"{cause}. Game mode isn't managing this app.");

            if (_throttleSeconds >= 15 && thermal)
            {
                if (gaming && _config.GameTempTarget < 100)
                    advice.Add(new Advice("raise-limit", $"Raise the CPU limit from {_config.GameTempTarget}°C to 100°C for a few hundred MHz more (the chip's own maximum is 105°C; the laptop runs hotter).", "Raise to 100°C"));
                advice.Add(new Advice("airflow", "Lift the back of the laptop or use a cooling pad: the fans are already at maximum.", null));
                advice.Add(new Advice("fps-cap", "Cap the game's frame rate a little below your average FPS. Steady frames beat spikes and throttle dips.", null));
            }
            if (_throttleSeconds >= 5 && !gaming)
            {
                if (!_config.GameModeEnabled)
                    advice.Add(new Advice("enable-game-mode", "Turn on Game mode so D-Helper can undervolt and boost the fans automatically.", "Turn on"));
                else
                    advice.Add(new Advice("add-game", "Add this game's .exe name to the Games list so Game mode manages it.", null));
                if (_config.PerformanceMode != AsusAcpi.ModeTurbo)
                    advice.Add(new Advice("turbo", "Switch to Turbo for higher fan speeds and power limits.", "Switch to Turbo"));
            }
            if (_throttleSeconds == 1) AddEvent("warn", cause);
        }

        lock (_events) _advice = advice;
    }

    private void SetHealth(Health health, string title, string detail)
    {
        if (health != _health && health == Health.Optimal && _health is Health.Watch or Health.Throttling)
            AddEvent("good", "Back to full speed");
        _health = health;
        _healthTitle = title;
        _healthDetail = detail;
    }

    /// <summary>Emergency path: back to the safe offset and the original temperature limit.</summary>
    public void SafeRevert()
    {
        try
        {
            if (_smu.IsReady)
            {
                _smu.SetCurveOptimizerAll(_config.SafeUndervolt);
                if (_phase is Phase.GameIdle or Phase.GameUndervolted) _smu.SetTctlLimit(_originalTctlLimit);
                _ceilingW = null; // EnterGame loads it again
                RemovePowerCap(null);
            }
            try { File.Delete(MarkerPath); } catch { }
        }
        catch { }
    }

    /// <summary>Called after waking from sleep: the SMU lost its settings, so start the game state over.</summary>
    public void OnResume()
    {
        lock (_tickLock)
        {
            _desktopMode = -1; // saved settings get re-applied on resume; the saver re-asserts Silent next tick
            if (_phase is Phase.GameIdle or Phase.GameUndervolted)
            {
                try { File.Delete(MarkerPath); } catch { }
                _capW = null;           // the SMU lost the cap too
                _phase = Phase.Waiting; // next tick re-enters the game cleanly
            }
        }
    }

    // ---------- helpers ----------

    private void AddEvent(string kind, string text)
    {
        lock (_events)
        {
            _events.AddFirst(new Event(DateTime.Now, kind, text));
            while (_events.Count > 40) _events.RemoveLast();
        }
    }

    private int SampleCpuLoad()
    {
        if (!GetSystemTimes(out long idle, out long kernel, out long user)) return 0;
        long total = kernel + user; // kernel time includes idle
        long dIdle = idle - _prevIdle, dTotal = total - _prevTotal;
        _prevIdle = idle;
        _prevTotal = total;
        return dTotal <= 0 ? 0 : (int)Math.Clamp(100 - dIdle * 100 / dTotal, 0, 100);
    }

    private void SampleClock()
    {
        if (_perfCounter == null || _baseMhz <= 0) return;
        try
        {
            _clockMhz = (int)(_baseMhz * _perfCounter.NextValue() / 100f);
            if (LastCpuLoad >= GamingLoadPct) _peakClockMhz = Math.Max(_peakClockMhz, _clockMhz);
        }
        catch { _clockMhz = 0; }
    }

    private static int ReadBaseMhz()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("~MHz") is int mhz ? mhz : 3300;
        }
        catch { return 3300; }
    }

    private void SetPhase(Phase phase, string text)
    {
        _phase = phase;
        StatusText = text;
    }

    private void OpenCsv(string game)
    {
        try
        {
            string path = Path.Combine(AppConfig.Folder, $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Path.GetFileNameWithoutExtension(game)}.csv");
            _csv = new StreamWriter(path) { AutoFlush = true };
            _csv.WriteLine("time,cpu_load,clock_mhz,tctl,tctl_limit,stapm_w,slow_w,fast_w,undervolt_on,cooling_boost,fan_cpu_rpm,fan_gpu_rpm,power_cap_w,lag,fps,fps_low,strategy,mode,budget_w,foreground,gpu_temp,quiet_fans");
        }
        catch { _csv = null; }
    }

    private void WriteCsv()
    {
        var t = LastTelemetry;
        if (_csv == null || t == null) return;
        _csv.WriteLine(string.Join(",", DateTime.Now.ToString("HH:mm:ss"), LastCpuLoad, _clockMhz, t.TctlValue.ToString("F1"), t.TctlLimit.ToString("F0"),
            t.StapmValue.ToString("F1"), t.SlowValue.ToString("F1"), t.FastValue.ToString("F1"),
            _phase == Phase.GameUndervolted ? 1 : 0, _coolingBoost ? 1 : 0,
            _acpi.GetFanRpm(AsusAcpi.FanCpu), _acpi.GetFanRpm(AsusAcpi.FanGpu),
            _capW?.ToString() ?? "", _lagMark ? 1 : 0,
            _fpsAvg?.ToString("F1") ?? "", _fpsLow?.ToString("F1") ?? "", _strategy, ModeName(_currentMode), _budgetW,
            _gameForeground ? 1 : 0, LastGpu?.TempC?.ToString("F0") ?? "", _quietFans ? 1 : 0));
        _lagMark = false;
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_tickLock)
        {
            if (_phase is Phase.GameIdle or Phase.GameUndervolted) LeaveGame("D-Helper closing");
            SafeRevert();
            _csv?.Dispose();
            _perfCounter?.Dispose();
            _fps.Dispose();
            if (Guard != GuardState.Normal) GuardRelease("D-Helper closing");
            _gpu.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
