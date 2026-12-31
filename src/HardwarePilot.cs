namespace DHelper;

/// <summary>
/// Carries out the hardware settings Claude chooses, without asking the player, and checks each change against the frames.
///
/// Same promise as <see cref="PowerGovernor"/>: a change that costs frames is undone, at once if it costs a lot. Claude
/// decides what to change; this class decides whether it stays. No hardware access, so tests/ can run it.
/// </summary>
public sealed class HardwarePilot
{
    /// <summary>null / "auto" = D-Helper's own choice. CpuLimitC and Undervolt can only be gentler than the player's own settings.</summary>
    public sealed record Plan(int? CpuLimitC = null, int? Undervolt = null, string Mode = "auto", string Fans = "auto")
    {
        public static readonly Plan Default = new();
    }

    public sealed record Reading(DateTime Now, double? Fps, double? Low, int FanRpm, double PowerW, double CpuC, bool Measurable, int TargetFps);

    /// <summary>What a change did. Claude gets these back, so it learns within the session.</summary>
    public sealed record Outcome(string Time, string Change, string Result, double FpsBefore, double FpsAfter, double LowBefore, double LowAfter,
        int FanBefore, int FanAfter, int PowerBefore, int PowerAfter);

    private const int BaselineSeconds = 30, MinBaseline = 10, SettleSeconds = 8, MeasureSeconds = 30, TimeoutSeconds = 180, BadSeconds = 3, FadeSeconds = 20,
        RecheckSeconds = 120, RecheckMaxSeconds = 600, RecheckMeasureSeconds = 12, RecheckTimeoutSeconds = 45;

    private readonly List<Reading> _recent = new(), _trial = new();
    private Plan _before = Plan.Default;
    private Plan? _next;
    private (double Fps, double Low, double Fan, double W) _base;
    private DateTime _since;
    private int _bad, _faded;
    private double _keptFps;
    private bool _reverse;            // trying D-Helper's own settings again, to see whether the kept plan still costs nothing
    private DateTime _recheckAt;
    private int _recheckEvery = RecheckSeconds;

    public Plan Current { get; private set; } = Plan.Default;
    public bool Testing { get; private set; }
    /// <summary>Testing the way back rather than a new change.</summary>
    public bool Rechecking => _reverse;
    public bool Pending => _next != null;
    public double KeptFps => _keptFps;
    public List<Outcome> Outcomes { get; } = new();
    public Outcome? Last => Outcomes.Count == 0 ? null : Outcomes[^1];

    /// <summary>A new game, with the plan that was kept for it last time (and the frame rate it was kept at).</summary>
    public void Start(Plan? kept = null, double keptFps = 0)
    {
        Current = kept ?? Plan.Default;
        _keptFps = keptFps;
        _next = null;
        Testing = _reverse = false;
        _bad = _faded = 0;
        _recheckEvery = RecheckSeconds;
        _recheckAt = DateTime.MinValue;
        _recent.Clear(); _trial.Clear(); Outcomes.Clear();
    }

    public void Propose(Plan plan) => _next = plan == Current ? null : plan;

    /// <summary>The player felt a stutter: everything Claude changed goes back.</summary>
    public bool Reset()
    {
        _next = null;
        Testing = _reverse = false;
        bool changed = Current != Plan.Default;
        Current = Plan.Default;
        return changed;
    }

    /// <summary>Once a second. Returns true when Current changed (or was judged) and should be applied (or shown).</summary>
    public bool Tick(Reading r)
    {
        Rechecked = false;
        if (_reverse) return TickReverse(r);
        if (Testing)
        {
            if (!r.Measurable || r.Fps == null || r.Low == null)
            {
                // Menus, tabbing out, freezes: no verdict possible. A change nobody could check doesn't stay.
                if ((r.Now - _since).TotalSeconds < TimeoutSeconds) return false;
                return Finish(r.Now, false, "undone: couldn't be measured");
            }
            bool fine = r.Fps >= r.TargetFps * 0.97;
            // A big drop, or a game that held its target and now clearly doesn't.
            _bad = !fine && (r.Fps < _base.Fps * 0.8 || (_base.Fps >= r.TargetFps * 0.97 && r.Fps < r.TargetFps * 0.92)) ? _bad + 1 : 0;
            if (_bad >= BadSeconds) { _trial.Add(r); return Finish(r.Now, false, "undone at once: frames dropped"); }
            if ((r.Now - _since).TotalSeconds < SettleSeconds) return false;
            _trial.Add(r);
            if (_trial.Count < MeasureSeconds) return (r.Now - _since).TotalSeconds >= TimeoutSeconds && Finish(r.Now, false, "undone: couldn't be measured");
            var a = Avg(_trial);
            bool held = (a.Fps >= r.TargetFps * 0.97 || a.Fps >= _base.Fps * 0.97) && (a.Low >= r.TargetFps * 0.85 || a.Low >= _base.Low * 0.93);
            return Finish(r.Now, held, held ? "kept" : "undone: cost frames");
        }

        if (!r.Measurable || r.Fps is not double fps || r.Low == null) return false;
        _recent.Add(r);
        if (_recent.Count > BaselineSeconds) _recent.RemoveAt(0);

        // A kept plan is still a saving: when the frames it was kept at are gone for a while, D-Helper's own settings come back.
        if (Current != Plan.Default)
        {
            double need = r.TargetFps * 0.97;
            if (_keptFps > 0) need = Math.Min(need, _keptFps * 0.88);
            _faded = fps < need ? _faded + 1 : 0;
            if (_faded >= FadeSeconds)
            {
                Note(r.Now, Describe(Current, Plan.Default), "back to normal: the game got heavier", Avg(_recent), Avg(_recent));
                Current = Plan.Default;
                _faded = 0;
                _recent.Clear();
                return true;
            }
        }

        // Under target there is no telling from the frame rate alone whether the plan holds the game back by now: compare again.
        if (_recheckAt == DateTime.MinValue) _recheckAt = r.Now.AddSeconds(_recheckEvery);
        if (Current != Plan.Default && _next == null && r.Now >= _recheckAt && _recent.Count >= BaselineSeconds)
        {
            var now = Avg(_recent);
            if (now.Fps >= r.TargetFps * 0.97 && now.Low >= r.TargetFps * 0.85) { _recheckAt = r.Now.AddSeconds(30); return false; }
            if (_keptFps > 0 && Math.Abs(now.Fps - _keptFps) > _keptFps * 0.12) _recheckEvery = RecheckSeconds;   // another scene
            _before = Current;
            _base = now;
            _trial.Clear();
            _since = r.Now;
            _reverse = Testing = true;
            Current = Plan.Default;
            return true;
        }

        if (_next is { } next && _recent.Count >= MinBaseline)
        {
            _next = null;
            _before = Current;
            _base = Avg(_recent);
            _trial.Clear();
            _bad = _faded = 0;
            _since = r.Now;
            Current = next;
            Testing = true;
            return true;
        }
        return false;
    }

    private bool TickReverse(Reading r)
    {
        bool timeout = (r.Now - _since).TotalSeconds >= RecheckTimeoutSeconds;
        if (!timeout && (!r.Measurable || r.Fps == null || r.Low == null || (r.Now - _since).TotalSeconds < SettleSeconds)) return false;
        if (!timeout) _trial.Add(r);
        if (!timeout && _trial.Count < RecheckMeasureSeconds) return false;
        _reverse = Testing = false;
        _recent.Clear();
        var a = _trial.Count > 0 ? Avg(_trial) : _base;
        if (timeout || a.Fps > _base.Fps * 1.03 || a.Low > _base.Low * 1.07)
        {
            Note(r.Now, Describe(_before, Plan.Default), timeout ? "back to normal: couldn't be checked" : "back to normal: more frames without it", _base, a);
            _recheckEvery = RecheckSeconds;
            return true;
        }
        Current = _before;               // still costs nothing: carry on with it, look again later
        _keptFps = _base.Fps;
        _recheckEvery = Math.Min(RecheckMaxSeconds, _recheckEvery * 2);
        _recheckAt = r.Now.AddSeconds(_recheckEvery);
        Rechecked = true;
        return true;
    }

    /// <summary>The last change of Current was only a recheck that confirmed it: nothing to report.</summary>
    public bool Rechecked { get; private set; }

    private bool Finish(DateTime now, bool keep, string result)
    {
        var after = _trial.Count > 0 ? Avg(_trial) : _base;
        Note(now, Describe(_before, Current), result, _base, after);
        if (keep) { _keptFps = after.Fps; _recheckEvery = RecheckSeconds; _recheckAt = now.AddSeconds(_recheckEvery); }
        else Current = _before;
        Testing = false;
        _recent.Clear();
        return true;
    }

    private void Note(DateTime now, string change, string result, (double Fps, double Low, double Fan, double W) b, (double Fps, double Low, double Fan, double W) a)
    {
        Outcomes.Add(new Outcome(now.ToString("HH:mm:ss"), change, result, Math.Round(b.Fps, 1), Math.Round(a.Fps, 1), Math.Round(b.Low, 1), Math.Round(a.Low, 1),
            (int)b.Fan, (int)a.Fan, (int)b.W, (int)a.W));
        if (Outcomes.Count > 12) Outcomes.RemoveAt(0);
    }

    public static string Describe(Plan from, Plan to)
    {
        var parts = new List<string>();
        if (from.CpuLimitC != to.CpuLimitC) parts.Add(to.CpuLimitC is int c ? $"CPU limit {c}°C" : "CPU limit back to yours");
        if (from.Undervolt != to.Undervolt) parts.Add(to.Undervolt is int u ? $"undervolt {u}" : "undervolt back to yours");
        if (from.Mode != to.Mode) parts.Add(to.Mode == "auto" ? "mode automatic" : $"{char.ToUpperInvariant(to.Mode[0])}{to.Mode[1..]} mode");
        if (from.Fans != to.Fans) parts.Add($"fans {to.Fans}");
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }

    private static (double Fps, double Low, double Fan, double W) Avg(List<Reading> l) =>
        l.Count == 0 ? default : (l.Average(x => x.Fps ?? 0), l.Average(x => x.Low ?? 0), l.Average(x => x.FanRpm), l.Average(x => x.PowerW));
}
