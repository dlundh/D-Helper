using DHelper;

// Runs the power governor through fixed situations taken from real sessions and through thousands of random games.
// The promise under test: D-Helper never holds a struggling game back for more than a few seconds.
int failures = 0;
const int MaxW = 110, MinW = 25, Target = 60;
bool verbose = args.Contains("-v");

void Check(bool ok, string what) { if (!ok) { failures++; Console.WriteLine("  FAIL  " + what); } else if (verbose) Console.WriteLine("  ok    " + what); }

Result Run(IEnumerable<Scene> scenes, int seed, int? good = null, int? need = null, Action<PowerGovernor, int, DateTime>? each = null, bool log = false)
{
    var rnd = new Random(seed);
    var pc = new Laptop(rnd);
    var g = new PowerGovernor();
    var now = new DateTime(2026, 12, 31, 8, 0, 0);
    g.Start(now, MaxW, MinW, good, need);
    var r = new Result();
    int budget = MaxW, run = 0, sec = 0;
    foreach (var s in scenes)
        for (int i = 0; i < s.Seconds; i++, sec++)
        {
            now = now.AddSeconds(1);
            pc.Step(s, budget);
            // Held back = clearly fewer frames than full power would give right now, and under what the player asked for.
            double could = Math.Min(Target, Laptop.TrueFps(s, MaxW)), has = Laptop.TrueFps(s, budget);
            bool held = !s.Background && has < could * 0.93;
            run = held ? run + 1 : 0;
            if (held) r.Held++;
            r.LongestHeld = Math.Max(r.LongestHeld, run);
            r.Seconds++; r.WattSeconds += pc.PowerW; r.FullWattSeconds += Math.Min(MaxW, s.FullW * 1.25);
            if (budget < s.CliffW) r.ChokedNow++; else r.ChokedNow = 0;
            r.LongestChoked = Math.Max(r.LongestChoked, r.ChokedNow);
            each?.Invoke(g, sec, now);
            budget = g.Tick(new PowerGovernor.Sample(now, s.NoFps ? null : s.Background ? 10 : pc.Fps, s.NoFps ? null : s.Background ? 6 : pc.Low,
                pc.Load, pc.Clock, pc.PowerW, pc.TempC, 95, !s.Background, MaxW, MinW, Target));
            while (g.TryNextDecision(out var d)) if (log) Console.WriteLine($"    {sec,5}s {d.Text}");
        }
    r.EndW = budget; r.Restores = g.Restores; r.Proven = g.ProvenW; r.Needed = g.NeededMoreThanW;
    return r;
}

string Show(Result r) => $"held back {r.Held}s of {r.Seconds}s (longest {r.LongestHeld}s), choked {r.LongestChoked}s, {r.AvgW:F0} W vs {r.FullAvgW:F0} W, ends at {r.EndW} W, {r.Restores} restores";

Scene Menu(int s) => new() { Name = "menu", Seconds = s, CpuFps = 400, GpuFps = 140, FullW = 60, CliffW = 30 };
Scene Heavy(int s) => new() { Name = "heavy", Seconds = s, CpuFps = 75, GpuFps = 57, FullW = 105, CliffW = 58, GpuModeLoss = 0.12 };

Console.WriteLine("Situations from real sessions");
{
    var r = Run([Menu(70), Heavy(600)], 1, log: verbose);
    Console.WriteLine("  Kingdom Come, 2026-12-31: fast menu, then a heavy scene. " + Show(r));
    Check(r.LongestHeld <= 5 && r.LongestChoked <= 3, "menu into heavy scene");

    r = Run([Menu(3600), Heavy(600)], 2, log: verbose);
    Console.WriteLine("  An hour in the menu first. " + Show(r));
    Check(r.LongestHeld <= 5 && r.LongestChoked <= 3, "long menu into heavy scene");
    Check(r.AvgW < r.FullAvgW - 5, "an hour in a menu saves power");

    var tab = Heavy(300); tab.Background = true;
    r = Run([Menu(400), tab, Heavy(120)], 3, log: verbose);
    Console.WriteLine("  Tabbed out while the heavy scene loads. " + Show(r));
    Check(r.LongestChoked <= 3, "choke is released while tabbed out");

    var capped = new Scene { Name = "capped", Seconds = 3600, CpuFps = 100, GpuFps = 110, FullW = 90, CliffW = 35, FrameCap = 60 };
    r = Run([capped], 4, log: verbose);
    Console.WriteLine("  Capped at 60 fps with frames to spare (PoE2). " + Show(r));
    Check(r.Held <= 40, "capped game keeps its frames"); Check(r.EndW <= 80, "capped game ends at low power");

    var gpuBound = new Scene { Name = "gpu-bound", Seconds = 3600, CpuFps = 120, GpuFps = 48, FullW = 90, CliffW = 40, GpuModeLoss = 0 };
    r = Run([gpuBound], 5, log: verbose);
    Console.WriteLine("  Graphics card is the limit at 48 fps, CPU power buys nothing. " + Show(r));
    Check(r.EndW <= 95 || r.AvgW < r.FullAvgW - 8, "no watts wasted when they buy no frames"); Check(r.LongestHeld <= 6, "gpu-bound keeps its frames");

    r = Run([Heavy(3600)], 6, log: verbose);
    Console.WriteLine("  Needs everything and still misses 60 (BF6, Kingdom Come). " + Show(r));
    Check(r.Held < r.Seconds * 0.05, "struggling game stays at full power");

    var none = Heavy(120); none.NoFps = true;
    r = Run([Menu(300), none], 7);
    Check(r.LongestHeld <= 8, "no frame rate reading: full power");

    r = Run([Menu(300), Heavy(600)], 8, each: (g, sec, _) => { if (sec % 40 == 0) g.Suggest(25); });
    Console.WriteLine("  Suggestions of 25 W the whole time. " + Show(r));
    Check(r.LongestHeld <= 6 && r.LongestChoked <= 3, "bad suggestions can't hold a game back");

    r = Run([capped], 9, good: 60, need: null);
    Check(r.EndW <= 80, "learned budget is reached again");
    r = Run([Heavy(900)], 10, good: 30, need: null);
    Console.WriteLine("  Learned value is badly wrong (30 W). " + Show(r));
    Check(r.LongestHeld <= 6, "a wrong learned value can't hold a game back");
}

PilotTests.Run(Check);

int games = args.Select(a => int.TryParse(a, out int n) ? n : 0).DefaultIfEmpty(0).Max();
if (games == 0) games = 5000;
Console.WriteLine($"{games} random games");
var all = new List<(int Seed, Result R)>();
for (int seed = 1000; seed < 1000 + games; seed++) all.Add((seed, Run(RandomGame(seed), seed, Maybe(seed, 7), Maybe(seed, 13), each: seed % 3 == 0 ? RandomHints(seed) : null)));
double held = 100.0 * all.Sum(x => (double)x.R.Held) / all.Sum(x => (double)x.R.Seconds);
var worst = all.OrderByDescending(x => x.R.LongestHeld).First();
var worstChoke = all.OrderByDescending(x => x.R.LongestChoked).First();
var worstShare = all.OrderByDescending(x => (double)x.R.Held / x.R.Seconds).First();
Console.WriteLine($"  held back {held:F2} % of the time; longest stretch {worst.R.LongestHeld}s (seed {worst.Seed}); longest choke {worstChoke.R.LongestChoked}s (seed {worstChoke.Seed}); worst game {100.0 * worstShare.R.Held / worstShare.R.Seconds:F1} % (seed {worstShare.Seed})");
Console.WriteLine($"  average {all.Average(x => x.R.AvgW):F0} W instead of {all.Average(x => x.R.FullAvgW):F0} W");
var hist = all.GroupBy(x => x.R.LongestHeld).OrderBy(x => x.Key).Select(x => $"{x.Key}s:{x.Count()}");
Console.WriteLine("  longest stretch per game: " + string.Join("  ", hist));
// A new scene can look exactly like the old one on every sensor while full power would give more. Only the periodic
// re-measurement finds that, so the hard limit is that interval plus the measurement; nearly all games stay under 15 s.
Check(worst.R.LongestHeld <= 75, "no random game is held back longer than 75 s at a time");
Check(all.Count(x => x.R.LongestHeld > 15) <= games * 0.002, "at most 2 in 1000 games are ever held back longer than 15 s");
Check(worstChoke.R.LongestChoked <= 5, "no random game is choked longer than 5 s");
Check(held < 2, "held back less than 2 % of the time overall");
Check(all.Average(x => x.R.AvgW) < all.Average(x => x.R.FullAvgW) - 5, "random games use less power");

if (args.FirstOrDefault(a => a.StartsWith("seed=")) is string one) { int sd = int.Parse(one[5..]); foreach (var s in RandomGame(sd)) Console.WriteLine($"  {s.Seconds}s cpu {s.CpuFps:F0} gpu {s.GpuFps:F0} full {s.FullW:F0} cliff {s.CliffW:F0} cap {s.FrameCap:F0} loss {s.GpuModeLoss:F2} noise {s.Noise:F2} bg {s.Background}"); Console.WriteLine(Show(Run(RandomGame(sd), sd, Maybe(sd, 7), Maybe(sd, 13), sd % 3 == 0 ? RandomHints(sd) : null, true))); }

Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

static int? Maybe(int seed, int salt) { var r = new Random(seed * salt); return r.Next(3) == 0 ? r.Next(25, 111) : null; }
static Action<PowerGovernor, int, DateTime> RandomHints(int seed) { var r = new Random(seed ^ 77); return (g, sec, now) => { if (r.Next(90) == 0) g.Suggest(r.Next(-50, 300)); if (r.Next(1500) == 0) g.RestoreNow(now, 600, true); }; }

static List<Scene> RandomGame(int seed)
{
    var r = new Random(seed * 31 + 5);
    double U(double a, double b) => a + (b - a) * r.NextDouble();
    double cap = r.Next(3) == 0 ? r.Next(2) == 0 ? 60 : 144 : 1e9, loss = r.Next(2) == 0 ? U(0, 0.2) : 0, noise = U(0.01, 0.08);
    var list = new List<Scene>();
    for (int i = 0, n = r.Next(3, 14); i < n; i++)
    {
        double full = U(35, 115);
        list.Add(new Scene
        {
            Seconds = r.Next(4) == 0 ? r.Next(3, 30) : r.Next(30, 900),
            CpuFps = Math.Exp(U(Math.Log(35), Math.Log(500))), GpuFps = Math.Exp(U(Math.Log(30), Math.Log(600))),
            FullW = full, CliffW = full * U(0.2, 0.65), FrameCap = cap, GpuModeLoss = loss, Noise = noise,
            HitchChance = U(0, 0.01), Background = r.Next(9) == 0, NoFps = r.Next(25) == 0,
        });
    }
    return list;
}

sealed class Result
{
    public int Held, LongestHeld, Seconds, LongestChoked, ChokedNow, EndW, Restores;
    public int? Proven, Needed;
    public double WattSeconds, FullWattSeconds;
    public double AvgW => WattSeconds / Seconds;
    public double FullAvgW => FullWattSeconds / Seconds;
}
