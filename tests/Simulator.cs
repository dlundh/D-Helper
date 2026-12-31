using DHelper;

/// <summary>
/// A stand-in for the laptop and a game. Not a physics model: it only has to be wrong in many different ways, so that
/// a controller tuned to one laptop or one game fails here. The fixed points come from the G513QY's session logs:
/// ~3.5 GHz at 110 W and 0.4-1 GHz at 51 W in Kingdom Come, 4+ GHz in its menu at 66 W.
/// </summary>
public sealed class Scene
{
    public string Name = "";
    public int Seconds;
    public double CpuFps;       // frames per second the CPU could prepare at 3.5 GHz
    public double GpuFps;       // frames per second the GPU could draw in Turbo
    public double FullW;        // power the CPU needs for 3.5 GHz in this scene
    public double CliffW;       // below this the CPU falls off a cliff (0.4-1 GHz)
    public double FrameCap = 1e9;
    public double GpuModeLoss;  // how much the GPU loses in Balanced (twice that in Silent)
    public double Noise = 0.03, HitchChance = 0.003;
    public bool Background, NoFps;
}

public sealed class Laptop(Random rnd)
{
    private readonly Queue<double> _fps = new(), _low = new();
    public double Fps, Low, PowerW, TempC = 70;
    public int Clock, Load;

    public static double ClockAt(Scene s, double w) =>
        w < s.CliffW ? 500 + 600 * w / s.CliffW : Math.Min(4200, 3500 * Math.Pow(w / s.FullW, 0.45));

    public static double TrueFps(Scene s, double w)
    {
        double gpu = s.GpuFps * (w <= 45 ? 1 - 2 * s.GpuModeLoss : w <= 85 ? 1 - s.GpuModeLoss : 1);
        return Math.Min(s.FrameCap, Math.Min(gpu, s.CpuFps * ClockAt(s, w) / 3500));
    }

    public void Step(Scene s, int budgetW)
    {
        Clock = (int)ClockAt(s, budgetW);
        double f = TrueFps(s, budgetW) * (1 + (rnd.NextDouble() * 2 - 1) * s.Noise);
        _fps.Enqueue(f);
        while (_fps.Count > 2) _fps.Dequeue();
        Fps = _fps.Average();
        // Like the real monitor, the 1% low looks back 10 s: one hitch, or the scene before, stays visible that long.
        _low.Enqueue(f * (0.95 - s.Noise) * (rnd.NextDouble() < s.HitchChance ? 0.5 : 1));
        while (_low.Count > 10) _low.Dequeue();
        Low = Math.Min(Fps, _low.Min());
        bool choked = budgetW < s.CliffW;
        Load = choked ? 95 : (int)Math.Clamp(30 + 60 * Fps / Math.Max(1, s.CpuFps * Clock / 3500.0) * 0.6, 5, 100);
        PowerW = Math.Min(budgetW, choked ? budgetW : s.FullW * 1.25);
        TempC = 45 + PowerW * 0.45;
    }
}
