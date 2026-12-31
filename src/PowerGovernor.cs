namespace DHelper;

/// <summary>
/// Decides how much CPU power a game gets, without having to know what the game is doing.
///
/// The older controller tried to recognise situations (menu, loading screen, firmware throttle, GPU-bound...) and had
/// a rule for each; every situation nobody had thought of was a bug. This one follows four rules instead:
///
///   1. Full power is the default. Anything less is a saving that has to keep proving itself.
///   2. If the saving might be holding the game back, give the power back first and find out why afterwards.
///   3. A saving is proven only by measuring it against the power before it, and only for as long as the frame rate
///      it was measured at holds.
///   4. What was learned (per game, or suggested by Claude) only chooses what to try next. It can never delay rule 2.
///
/// No hardware access and no clock of its own, so tests/ can run it through thousands of random games.
/// </summary>
public sealed class PowerGovernor
{
    /// <summary>One second of readings. Low is the 1% low. PowerW is what the CPU draws, MaxW what it may draw at most.</summary>
    public readonly record struct Sample(DateTime Now, double? Fps, double? Low, int CpuLoad, int ClockMhz,
        double PowerW, double TempC, double TempLimitC, bool Foreground, int MaxW, int MinW, int TargetFps);

    public sealed record Decision(string Kind, string Text);

    private enum State { Hold, Trial, Recheck, Recover }

    // How fast it reacts
    private const int ShortSeconds = 2, LowShortSeconds = 4, StarvedSeconds = 2, NoFpsSeconds = 5, ReturnSettleSeconds = 4;
    // How it measures
    private const int SettleSeconds = 3, MeasureSeconds = 8, MeasureTimeoutSeconds = 45;
    // How eagerly it saves
    private const int FirstTrialSeconds = 45, EasyWaitSeconds = 8, NormalWaitSeconds = 30, AfterFailSeconds = 60, ReferenceMaxAgeSeconds = 120, PinnedReferenceMaxAgeSeconds = 45, ReferenceShiftSeconds = 3;
    private const int FailHoldSeconds = 180, FailHoldMaxSeconds = 1200, ProvenSeconds = 60, TrustStepSeconds = 120, LowStrikeSeconds = 90;
    private const double EasyStep = 0.85, NormalStep = 0.92, UnknownGameFloor = 0.6, TrustStep = 0.05;
    // What counts as "the frames are there"
    private const double OnTargetFps = 0.97, OnTargetLow = 0.85, HoldFps = 0.94, HoldLow = 0.85, MaxLoss = 0.02, MaxLowLoss = 0.03;

    private State _state;
    private int _maxW, _fromW, _triedW;
    private bool _full = true;                      // at full power, whatever full power currently is
    private DateTime _since, _nextTrial, _foregroundAt, _provenSince, _trustSince, _refAt, _failUntil;
    private readonly List<(double Fps, double Low)> _recent = new(), _trial = new(), _recheck = new();
    private (double Fps, double Low)? _ref, _before; // what this scene gave before the saving; what it gave when it fell short
    private int _shortSec, _lowShortSec, _starvedSec, _noFpsSec, _failFloorW, _fails, _failedAtW, _trustFloorW;
    private int _lowStrikeW;
    private DateTime _lowStrikeAt;
    private double _refClock, _refLoad;
    private double _loadSum, _loadN;   // average load since the budget last changed
    private int _shiftSec, _resumeW;
    private (double Fps, double Low)? _resumeRef;
    private int? _goodW, _hintW;
    private bool _wasForeground = true, _ready;
    private readonly Queue<Decision> _decisions = new();

    public int BudgetW { get; private set; }
    public bool FullPower => _full;
    /// <summary>In the middle of a power test or of giving power back.</summary>
    public bool Busy => _state != State.Hold;
    /// <summary>Lowest budget that held the frames for a minute this session.</summary>
    public int? ProvenW { get; private set; }
    /// <summary>Highest budget that demonstrably cost frames this session.</summary>
    public int? NeededMoreThanW { get; private set; }
    public int Restores { get; private set; }
    public bool ShortAtFullPower { get; private set; }
    public string Status { get; private set; } = "";
    public bool TryNextDecision(out Decision d) => _decisions.TryDequeue(out d!);

    /// <summary>A new game. learnedGoodW: what was enough in earlier sessions; learnedNeedW: what was not.</summary>
    public void Start(DateTime now, int maxW, int minW, int? learnedGoodW = null, int? learnedNeedW = null)
    {
        _maxW = BudgetW = maxW;
        _full = _wasForeground = true;
        _ready = false;
        _state = State.Hold;
        _since = _foregroundAt = _provenSince = _trustSince = _refAt = now;
        _nextTrial = now.AddSeconds(FirstTrialSeconds);
        _failUntil = DateTime.MinValue;
        _recent.Clear(); _trial.Clear(); _recheck.Clear(); _decisions.Clear();
        _ref = _before = null;
        _shortSec = _lowShortSec = _starvedSec = _noFpsSec = _failFloorW = _fails = _failedAtW = _lowStrikeW = Restores = 0;
        _refClock = 0;
        _goodW = learnedGoodW is int g && g < maxW ? Math.Max(g, minW) : null;
        _hintW = ProvenW = NeededMoreThanW = null;
        // An unknown game may turn out to need far more in its next scene than in this one: start careful, relax with proof.
        _trustFloorW = Math.Max(minW, Math.Max((int)(maxW * UnknownGameFloor), learnedNeedW is int n ? Math.Min(maxW, (int)(n * 1.05)) : 0));
        if (_goodW is int gw && learnedNeedW == null) _trustFloorW = Math.Min(_trustFloorW, Math.Max(minW, gw));
        Status = "Full power";
    }

    /// <summary>Something to try next (from Claude). Tried like any other saving: measured, and undone if it costs frames.</summary>
    public void Suggest(int watts) => _hintW = watts;

    /// <summary>Something else is being measured, or savings disturb the game: no new power tests before this.</summary>
    public void Postpone(DateTime until) { if (_nextTrial < until) _nextTrial = until; }

    /// <summary>The player felt a stutter, or the cap choked the CPU: full power now, no savings for a while.</summary>
    public void RestoreNow(DateTime now, int holdSeconds, bool blameBudget)
    {
        if (!_full && blameBudget) Blame(now, BudgetW);
        GoFull();
        _state = State.Hold;
        _since = now;
        _ref = null;
        _recent.Clear();
        _hintW = null;
        _nextTrial = now.AddSeconds(holdSeconds);
    }

    /// <summary>Our cap, not heat and not the firmware, is what holds the CPU down: it uses all we allow and crawls.</summary>
    public bool StarvedByCap(in Sample s) =>
        !_full && s.CpuLoad >= 50 && s.ClockMhz > 0 && s.ClockMhz < 0.4 * (_refClock > 0 ? _refClock : 3000)
        && s.PowerW >= BudgetW * 0.92 && s.TempC < s.TempLimitC - 5;

    /// <summary>Call once a second. Returns the budget in watts.</summary>
    public int Tick(in Sample s)
    {
        FollowMax(s.MaxW, s.MinW);
        var now = s.Now;

        // Works without a frame rate, so also while tabbed out.
        _starvedSec = StarvedByCap(s) ? _starvedSec + 1 : 0;
        if (_starvedSec >= StarvedSeconds)
        {
            Say("action", $"{BudgetW} W was choking the CPU ({s.ClockMhz / 1000.0:F1} GHz): back to full power");
            Restore(now, blame: true);
            return BudgetW;
        }

        if (!s.Foreground) { _wasForeground = false; Pause(); Status = "Holding (game in background)"; return BudgetW; }
        if (!_wasForeground) { _wasForeground = true; _foregroundAt = now; }
        if (_ready && (now - _foregroundAt).TotalSeconds < ReturnSettleSeconds) { Pause(); return BudgetW; }
        _ready = true;

        if (s.Fps is not double fps || s.Low is not double low)
        {
            // Nothing to prove a saving with.
            if (++_noFpsSec >= NoFpsSeconds && !_full) Restore(now, blame: false);
            Pause();
            return BudgetW;
        }
        _noFpsSec = 0;
        int target = s.TargetFps;
        bool onTarget = OnTarget(fps, low, target);
        ShortAtFullPower = _full && !onTarget;

        // Rule 2: less than full power, and fewer frames than wanted (or than this scene gave before the saving).
        if (!_full)
        {
            double needFps = target * OnTargetFps, needLow = target * OnTargetLow;
            if (_ref is { } r) { needFps = Math.Min(needFps, r.Fps * HoldFps); needLow = Math.Min(needLow, r.Low * HoldLow); }
            _shortSec = fps < needFps ? _shortSec + 1 : 0;
            _lowShortSec = low < needLow ? _lowShortSec + 1 : 0;
            bool collapsing = fps < needFps * 0.8 || (_ref is { } r2 && fps < r2.Fps * 0.6 && fps < needFps * 1.1);
            if (_shortSec >= ShortSeconds || _lowShortSec >= LowShortSeconds || collapsing)
            {
                _before = (fps, low);
                if (_state == State.Trial && !collapsing)
                {
                    // The step just taken did it: undo that step. If it is still short after that, the next check goes to full.
                    Say("info", $"{BudgetW} W cost frames ({fps:F0} fps, 1% low {low:F0}): back to {_fromW} W");
                    Blame(now, BudgetW);
                    Set(_fromW);
                    EnterHold(now, AfterFailSeconds);
                    return BudgetW;
                }
                Say("action", $"FPS fell to {fps:F0} (1% low {low:F0}) at {BudgetW} W: full power first, then see why");
                Restore(now, blame: false);
                return BudgetW;
            }
        }

        // Rule 3: still short of the target, and only "no worse than before" keeps the saving. If the scene is clearly another
        // one now (also a lighter one!), that comparison is worthless: full power, measure again.
        if (!_full && !onTarget && _state == State.Hold && _ref is { } was)
        {
            bool shifted = fps > was.Fps * 1.08 || Math.Abs(s.CpuLoad - _refLoad) > 15;
            _shiftSec = shifted ? _shiftSec + 1 : 0;
            if (_shiftSec >= ReferenceShiftSeconds) { _before = null; Restore(now, blame: false, count: false); return BudgetW; }
        }
        else _shiftSec = 0;

        double settled = (now - _since).TotalSeconds;
        if (settled < SettleSeconds) { _loadSum = _loadN = 0; return BudgetW; }
        _loadSum += s.CpuLoad; _loadN++;
        if (_full && s.CpuLoad >= 25 && s.ClockMhz > 0) _refClock = _refClock == 0 ? s.ClockMhz : _refClock * 0.97 + s.ClockMhz * 0.03;

        switch (_state)
        {
            case State.Hold:
                Add(_recent, fps, low, 15);
                if (_full) { _ref = null; Status = onTarget ? "Full power" : "Full power, still under target"; }
                else
                {
                    Status = $"{BudgetW} W holds the frames";
                    if ((now - _provenSince).TotalSeconds >= ProvenSeconds)
                    {
                        _provenSince = now;
                        _goodW = BudgetW;
                        ProvenW = Math.Min(ProvenW ?? int.MaxValue, BudgetW);
                    }
                    // Trust grows with time spent at the floor without losing frames.
                    if (BudgetW <= _trustFloorW + 1 && (now - _trustSince).TotalSeconds >= TrustStepSeconds)
                    {
                        _trustSince = now;
                        _trustFloorW = Math.Max(s.MinW, _trustFloorW - (int)Math.Ceiling(_maxW * TrustStep));
                    }
                    // Under target, "no frames lost" is relative to a measurement that ages: take a new one now and then.
                    // Sooner while the CPU uses all it may: then a new scene that looks the same could be running faster.
                    bool pinned = s.PowerW >= BudgetW * 0.95;
                    if (!onTarget && (now - _refAt).TotalSeconds >= (pinned ? PinnedReferenceMaxAgeSeconds : ReferenceMaxAgeSeconds))
                    {
                        var (resume, old) = (BudgetW, _ref);
                        _before = null;
                        Restore(now, blame: false, count: false);
                        (_resumeW, _resumeRef) = (resume, old);
                        return BudgetW;
                    }
                }
                if (now >= _nextTrial && _recent.Count >= MeasureSeconds) StartTrial(now, s);
                break;

            case State.Recover:
                Status = "Checking whether the power helped";
                Add(_recent, fps, low, 15);
                if (_recent.Count < MeasureSeconds) break;
                var after = Avg(_recent);
                if (_resumeW > 0 && _resumeRef is { } rr && after.Fps <= rr.Fps * 1.04 && after.Low <= rr.Low * 1.06)
                {
                    // Routine check: full power still gives no more. Back to the saving, with this as the new reference.
                    _ref = after;
                    _refAt = now;
                    Set(_resumeW);
                    _resumeW = 0;
                    EnterHold(now, NormalWaitSeconds);
                    break;
                }
                _resumeW = 0;
                if (_failedAtW > 0 && _before is { } b && WasTooLittle(now, b, after))
                {
                    Say("info", $"Full power gives {after.Fps:F0} fps (was {b.Fps:F0} at {_failedAtW} W): that was too little here");
                    Blame(now, _failedAtW);
                    EnterHold(now, AfterFailSeconds, keepSamples: true);
                }
                else
                {
                    // A hitch, or the scene got heavier: the saving wasn't at fault, so go straight back to it if it still holds.
                    if (_failedAtW > 0) _goodW = _failedAtW;
                    EnterHold(now, EasyWaitSeconds, keepSamples: true);
                }
                _failedAtW = 0;
                break;

            case State.Trial:
                Status = $"Testing {BudgetW} W";
                Add(_trial, fps, low, 60);
                if (_trial.Count < MeasureSeconds) { if (settled > MeasureTimeoutSeconds) Undo(now); break; }
                var t = Avg(_trial);
                if (OnTarget(t.Fps, t.Low, target)) Accept(now, t, t.Fps > target * 1.3);
                else
                {
                    // Under target anyway: it must match the old budget, measured before and after (scenes drift).
                    _state = State.Recheck;
                    _since = now;
                    _recheck.Clear();
                    _triedW = BudgetW;
                    Set(_fromW);
                }
                break;

            case State.Recheck:
                Status = $"Comparing {_triedW} W with {BudgetW} W";
                Add(_recheck, fps, low, 60);
                if (_recheck.Count < MeasureSeconds) { if (settled > MeasureTimeoutSeconds) EnterHold(now, NormalWaitSeconds); break; }
                var b1 = _ref ?? Avg(_recheck);
                var b2 = Avg(_recheck);
                var a = (Fps: (b1.Fps + b2.Fps) / 2, Low: (b1.Low + b2.Low) / 2);
                var m = Avg(_trial);
                int tried = _triedW;
                bool sameScene = Math.Abs(b1.Fps - b2.Fps) <= 0.12 * b1.Fps;
                if (sameScene && m.Fps >= a.Fps * (1 - MaxLoss) && m.Low >= a.Low * (1 - MaxLowLoss))
                {
                    _ref = a;
                    Set(tried);
                    Accept(now, m, easy: false);
                }
                else
                {
                    if (sameScene) Blame(now, tried);
                    _recent.Clear(); _recent.AddRange(_recheck);
                    EnterHold(now, sameScene ? AfterFailSeconds : NormalWaitSeconds, keepSamples: true);
                }
                break;
        }
        return BudgetW;
    }

    // ---------- steps ----------

    private void StartTrial(DateTime now, in Sample s)
    {
        int floor = Math.Max(_trustFloorW, now < _failUntil ? _failFloorW : 0);
        if (now >= _failUntil) _failFloorW = 0;
        var b = Avg(_recent);
        bool easy = b.Fps > s.TargetFps * 1.3 && b.Low > s.TargetFps;
        int next = Math.Max(floor, (int)(BudgetW * (easy ? EasyStep : NormalStep)));
        // Known or suggested: go straight there. A suggestion may go below the trust floor, never below a proven failure.
        if (_goodW is int g && g < next && g >= floor) next = g;
        if (_hintW is int h) { _hintW = null; if (h < BudgetW) next = Math.Max(h, Math.Max(s.MinW, now < _failUntil ? _failFloorW : 0)); }
        if (next > BudgetW - 2) { _nextTrial = now.AddSeconds(NormalWaitSeconds); return; }

        _fromW = BudgetW;
        _ref = b;
        _refAt = now;
        _state = State.Trial;
        _since = now;
        _trial.Clear();
        Set(next);
    }

    private void Accept(DateTime now, (double Fps, double Low) m, bool easy)
    {
        if (_loadN > 0) _refLoad = _loadSum / _loadN;
        Say("good", $"{_fromW} -> {BudgetW} W: still {m.Fps:F0} fps (1% low {m.Low:F0}), keeping it");
        _ref = _ref is { } r ? (Math.Min(r.Fps, m.Fps), Math.Min(r.Low, m.Low)) : m;
        _provenSince = _trustSince = now;
        _recent.Clear(); _recent.AddRange(_trial);
        EnterHold(now, easy ? EasyWaitSeconds : NormalWaitSeconds, keepSamples: true);
    }

    private void Undo(DateTime now)
    {
        Set(_fromW);
        EnterHold(now, NormalWaitSeconds);
    }

    private void EnterHold(DateTime now, int waitSeconds, bool keepSamples = false)
    {
        _state = State.Hold;
        _since = now;
        _provenSince = _trustSince = now;
        _shortSec = _lowShortSec = 0;
        if (!keepSamples) _recent.Clear();
        _nextTrial = now.AddSeconds(waitSeconds);
    }

    private void Restore(DateTime now, bool blame, bool count = true)
    {
        _failedAtW = blame || _before == null ? 0 : BudgetW;
        if (blame) Blame(now, BudgetW);
        if (count) Restores++;
        GoFull();
        _state = State.Recover;
        _since = now;
        _hintW = null;
        _ref = null;
        _recent.Clear();
        if (blame) _before = null;
        _resumeW = 0;
    }

    /// <summary>
    /// Did full power bring the frames back? A clearly higher frame rate says so at once. Better 1% lows alone may just be
    /// a hitch that has passed (shaders, streaming), so that counts only if it keeps happening around this budget.
    /// </summary>
    private bool WasTooLittle(DateTime now, (double Fps, double Low) before, (double Fps, double Low) after)
    {
        if (after.Fps > before.Fps * 1.05) return true;
        if (after.Low <= before.Low * 1.10) return false;
        bool again = _lowStrikeW > 0 && _failedAtW <= _lowStrikeW * 1.1 && (now - _lowStrikeAt).TotalSeconds < LowStrikeSeconds;
        _lowStrikeW = _failedAtW;
        _lowStrikeAt = now;
        return again;
    }

    /// <summary>This budget cost frames: stay above it for a while, longer each time.</summary>
    private void Blame(DateTime now, int watts)
    {
        _fails++;
        _failFloorW = Math.Max(now < _failUntil ? _failFloorW : 0, (int)Math.Ceiling(watts * 1.08));
        _failUntil = now.AddSeconds(Math.Min(FailHoldMaxSeconds, FailHoldSeconds * Math.Pow(2, Math.Min(_fails - 1, 6))));
        _trustFloorW = Math.Max(_trustFloorW, Math.Min(_maxW, watts));
        NeededMoreThanW = Math.Max(NeededMoreThanW ?? 0, watts);
        if (_goodW <= watts) _goodW = null;
        if (ProvenW <= watts) ProvenW = null;
    }

    private void GoFull() { _full = true; BudgetW = _maxW; _starvedSec = _shortSec = _lowShortSec = 0; }

    private void Set(int watts)
    {
        BudgetW = Math.Min(watts, _maxW);
        _full = BudgetW >= _maxW;
        _starvedSec = _shortSec = _lowShortSec = 0;
    }

    private void FollowMax(int maxW, int minW)
    {
        if (maxW == _maxW) return;
        _maxW = maxW;
        if (_full || BudgetW >= maxW) GoFull();
        _trustFloorW = Math.Clamp(_trustFloorW, Math.Min(minW, maxW), maxW);
    }

    /// <summary>Unmeasurable seconds don't count: a running test's clock and the waiting times stand still.</summary>
    private void Pause()
    {
        _shortSec = _lowShortSec = 0;
        var s = TimeSpan.FromSeconds(1);
        _since += s; _nextTrial += s; _provenSince += s; _trustSince += s; _refAt += s;
    }

    private static bool OnTarget(double fps, double low, int target) => fps >= target * OnTargetFps && low >= target * OnTargetLow;

    private static void Add(List<(double, double)> list, double fps, double low, int keep)
    {
        list.Add((fps, low));
        if (list.Count > keep) list.RemoveAt(0);
    }

    private static (double Fps, double Low) Avg(List<(double Fps, double Low)> l) =>
        l.Count == 0 ? (0, 0) : (l.Average(x => x.Fps), l.Average(x => x.Low));

    private void Say(string kind, string text) { if (_decisions.Count < 20) _decisions.Enqueue(new Decision(kind, text)); }
}
