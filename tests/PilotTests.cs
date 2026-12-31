using DHelper;
using Plan = DHelper.HardwarePilot.Plan;

/// <summary>Claude's hardware changes: whatever it chooses, a change that costs frames doesn't last.</summary>
public static class PilotTests
{
    private static readonly DateTime T0 = new(2026, 12, 31, 20, 0, 0);

    /// <summary>fps(plan, second) decides the frame rate; returns the pilot, seconds with clearly fewer frames than the default gives, and the longest such run.</summary>
    private static (HardwarePilot P, int Lost, int Longest) Play(int seconds, Func<Plan, int, double?> fps, Func<int, Plan?> claude, int seed = 1, Plan? start = null, double startFps = 0)
    {
        var rnd = new Random(seed);
        var p = new HardwarePilot();
        p.Start(start, startFps);
        int lost = 0, run = 0, longest = 0;
        for (int i = 0; i < seconds; i++)
        {
            if (claude(i) is { } c) p.Propose(c);
            double? f = fps(p.Current, i);
            double could = Math.Min(60, fps(Plan.Default, i) ?? 0);
            bool less = f is double v && v < could * 0.95;
            run = less ? run + 1 : 0; longest = Math.Max(longest, run); if (less) lost++;
            double? n = f * (1 + (rnd.NextDouble() - 0.5) * 0.04);
            p.Tick(new HardwarePilot.Reading(T0.AddSeconds(i), n, n * 0.9, 5000, 80, 85, f != null, 60));
        }
        return (p, lost, longest);
    }

    public static void Run(Action<bool, string> check)
    {
        Console.WriteLine("Claude's hardware changes");
        var cool = new Plan(CpuLimitC: 88);
        Func<int, Plan?> once = i => i == 40 ? cool : null;

        var (p, lost, longest) = Play(200, (_, _) => 60, once);
        check(p.Current == cool && p.Last?.Result == "kept", "a change that costs nothing stays");

        (p, lost, longest) = Play(200, (c, _) => c == cool ? 40 : 60, once);
        check(p.Current == Plan.Default && longest <= 4, $"a big loss is undone within seconds ({longest}s)");

        (p, lost, longest) = Play(200, (c, _) => c == cool ? 54 : 60, once);
        check(p.Current == Plan.Default && longest <= 5, $"losing the target is undone within seconds ({longest}s)");

        (p, lost, longest) = Play(200, (c, _) => c == cool ? 46 : 50, once);
        check(p.Current == Plan.Default && longest <= 45, $"a smaller loss under the target is undone after measuring ({longest}s)");

        (p, lost, longest) = Play(400, (c, i) => i > 45 ? null : 60, once);
        check(p.Current == Plan.Default, "a change nobody could measure doesn't stay");

        (p, lost, longest) = Play(400, (c, i) => i < 200 ? 60 : c == cool ? 35 : 58, once);
        check(p.Current == Plan.Default && longest <= 25, $"a kept change goes when the game gets heavier ({longest}s)");

        (p, lost, longest) = Play(100, (c, _) => c == cool ? 40 : 60, _ => null, start: cool, startFps: 60);
        check(p.Current == Plan.Default && longest <= 25, $"last session's settings go when they no longer hold ({longest}s)");

        // Claude at its worst: random settings every few minutes in random games.
        int worst = 0; double share = 0;
        for (int seed = 0; seed < 2000; seed++)
        {
            var r = new Random(seed);
            var effect = new Dictionary<Plan, double> { [Plan.Default] = 1 };
            double level = r.Next(35, 130);
            var levels = Enumerable.Range(0, 20).Select(_ => level * (0.7 + 0.6 * r.NextDouble())).ToArray();
            double Fps(Plan c, int i) { if (!effect.TryGetValue(c, out double e)) effect[c] = e = 0.4 + 0.65 * r.NextDouble(); return levels[i / 200] * e; }
            var x = Play(4000, (c, i) => Fps(c, i), i => i % 150 == 60 ? new Plan(r.Next(70, 100), -r.Next(0, 40), new[] { "auto", "silent", "turbo" }[r.Next(3)], new[] { "quiet", "auto" }[r.Next(2)]) : null, seed);
            worst = Math.Max(worst, x.Longest); share += x.Lost / 4000.0 / 2000;
        }
        Console.WriteLine($"  random settings in 2000 random games: fewer frames {share * 100:F1} % of the time, longest {worst}s");
        check(share < 0.05, "even random settings cost frames less than 5 % of the time");
        check(worst <= 660, "no kept change outlives its proof by more than the recheck interval");
    }
}
