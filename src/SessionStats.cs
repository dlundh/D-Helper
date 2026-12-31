namespace DHelper;

/// <summary>What a gaming session measured, condensed: per power level, and per 15 s for the last minutes. This is what Claude gets to see.</summary>
public sealed class SessionStats
{
    public sealed record Level(int PowerW, int Seconds, double Fps, double Low, double CpuC, double CpuGhz, int CpuLoad, int GpuLoad, double GpuC, int FanRpm);
    public sealed record Slice(string Time, int BudgetW, double Fps, double Low, double CpuC, double CpuGhz, int CpuLoad, int GpuLoad, double GpuC, int FanRpm);

    private sealed class Sum
    {
        public int N; public double Budget, Fps, Low, C, Ghz, Load, GLoad, GC, Fan;
        public void Add(int budget, double fps, double low, double c, int mhz, int load, int gload, double gc, int fan)
        { N++; Budget += budget; Fps += fps; Low += low; C += c; Ghz += mhz / 1000.0; Load += load; GLoad += gload; GC += gc; Fan += fan; }
    }

    private readonly SortedDictionary<int, Sum> _levels = new();
    private readonly Queue<Slice> _slices = new();
    private Sum _slice = new();
    private const int SliceSeconds = 15, KeepSlices = 20;   // 5 minutes

    public DateTime Started { get; } = DateTime.Now;
    public int Seconds { get; private set; }
    public int ShortSeconds { get; private set; }
    /// <summary>Seconds in a row, roughly, that the target was missed: up while short, down twice as fast when not.</summary>
    public int ShortStreak { get; private set; }
    public double AvgFps => Seconds == 0 ? 0 : _levels.Values.Sum(x => x.Fps) / Seconds;
    public double AvgLow => Seconds == 0 ? 0 : _levels.Values.Sum(x => x.Low) / Seconds;
    public double AvgW => Seconds == 0 ? 0 : _levels.Values.Sum(x => x.Budget) / Seconds;
    /// <summary>The budget that held the target for most of the time below full power (median), if there was at least 3 minutes of it.</summary>
    public int? HeldW { get { int n = _held.Values.Sum(), k = 0; if (n < 180) return null; foreach (var (w, c) in _held) if ((k += c) * 2 >= n) return w; return null; } }
    private readonly SortedDictionary<int, int> _held = new();
    public void Held(int budgetW) => _held[budgetW] = _held.GetValueOrDefault(budgetW) + 1;

    public double AvgFan => Seconds == 0 ? 0 : _levels.Values.Sum(x => x.Fan) / Seconds;

    public void Add(int budgetW, double fps, double low, double cpuC, int mhz, int cpuLoad, int gpuLoad, double? gpuC, int fanRpm, int targetFps)
    {
        Seconds++;
        bool isShort = fps < targetFps * 0.97 || low < targetFps * 0.85;
        if (isShort) ShortSeconds++;
        ShortStreak = isShort ? ShortStreak + 1 : Math.Max(0, ShortStreak - 2);
        int key = budgetW / 10 * 10;
        if (!_levels.TryGetValue(key, out var l)) _levels[key] = l = new Sum();
        l.Add(budgetW, fps, low, cpuC, mhz, cpuLoad, gpuLoad, gpuC ?? 0, fanRpm);
        _slice.Add(budgetW, fps, low, cpuC, mhz, cpuLoad, gpuLoad, gpuC ?? 0, fanRpm);
        if (_slice.N < SliceSeconds) return;
        var x = _slice; double n = x.N;
        _slices.Enqueue(new Slice(DateTime.Now.ToString("HH:mm:ss"), (int)(x.Budget / n), R(x.Fps / n), R(x.Low / n), R(x.C / n), R2(x.Ghz / n),
            (int)(x.Load / n), (int)(x.GLoad / n), R(x.GC / n), (int)(x.Fan / n)));
        while (_slices.Count > KeepSlices) _slices.Dequeue();
        _slice = new Sum();
    }

    public IReadOnlyList<Level> Levels() => _levels.Where(x => x.Value.N >= 5).Select(kv =>
    {
        var x = kv.Value; double n = x.N;
        return new Level((int)(x.Budget / n), x.N, R(x.Fps / n), R(x.Low / n), R(x.C / n), R2(x.Ghz / n), (int)(x.Load / n), (int)(x.GLoad / n), R(x.GC / n), (int)(x.Fan / n));
    }).ToList();

    public IReadOnlyList<Slice> Recent() => _slices.ToList();

    private static double R(double v) => Math.Round(v, 1);
    private static double R2(double v) => Math.Round(v, 2);
}
