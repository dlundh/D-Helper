using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DHelper;

/// <summary>
/// Discrete GPU temperature and load, for any program (not only games).
///
/// The ASUS firmware on the G513QY reports no GPU temperature (ATKACPI 0x00120097 reads nothing), so this asks
/// the Windows graphics kernel instead: D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA), the same source as
/// Task Manager's "GPU temperature". It needs no vendor software and works with any driver that implements
/// WDDM 2.9 performance data (AMD does: verified on the RX 6800M, 2026-12-15).
///
/// Load comes from the "GPU Engine" performance counters: per process and engine type on the discrete adapter.
/// The busiest engine type (3D, Compute, ...) is the GPU's load, and the process using it most is named, so a
/// background job such as a local AI model shows up even though it draws no frames.
/// </summary>
public sealed class GpuMonitor : IDisposable
{
    public sealed record Reading(float? TempC, int LoadPct, string? TopProcess, int TopProcessPct, string? Name);

    [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] private struct ADAPTERINFO { public uint hAdapter; public LUID Luid; public uint NumOfSources; public int bPrecise; }
    [StructLayout(LayoutKind.Sequential)] private struct ENUMADAPTERS2 { public uint NumAdapters; public IntPtr pAdapters; }
    [StructLayout(LayoutKind.Sequential)] private struct QUERYADAPTERINFO { public uint hAdapter; public int Type; public IntPtr pPrivateDriverData; public uint PrivateDriverDataSize; }
    [StructLayout(LayoutKind.Sequential)] private struct CLOSEADAPTER { public uint hAdapter; }

    [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref ENUMADAPTERS2 e);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QUERYADAPTERINFO q);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref CLOSEADAPTER c);

    private const int KMTQAITYPE_ADAPTERREGISTRYINFO = 8;  // D3DKMT_ADAPTERREGISTRYINFO: 4 x WCHAR[260], AdapterString first
    private const int KMTQAITYPE_ADAPTERTYPE = 15;         // D3DKMT_ADAPTERTYPE bit field
    private const int KMTQAITYPE_ADAPTERPERFDATA = 62;     // D3DKMT_ADAPTER_PERFDATA
    private const uint HybridDiscrete = 1u << 4, SoftwareDevice = 1u << 2;
    // D3DKMT_ADAPTER_PERFDATA (64 bytes): UINT32 index, 5 x ULONGLONG, then FanRPM, Power, Temperature (deci-°C).
    private const int PerfDataSize = 64, PerfTemperatureOffset = 56;

    private uint _handle;
    private string _luidKey = "";
    private string? _name;
    private DateTime _nextRetry = DateTime.MinValue;

    private PerformanceCounterCategory? _engines;
    private readonly Dictionary<string, CounterSample> _prev = new();
    private readonly Dictionary<int, string> _procNames = new();
    private int _loadPct, _topPct;
    private string? _topProcess;
    private int _ticks;

    public string Status { get; private set; } = "not started";

    public GpuMonitor()
    {
        Open();
        try { _engines = new PerformanceCounterCategory("GPU Engine"); }
        catch (Exception ex) { _engines = null; Log.Write("GPU load counters unavailable: " + ex.Message); }
    }

    /// <summary>Called once a second. Load is refreshed every 2 s (the counter category is large).</summary>
    public Reading Read()
    {
        float? temp = ReadTemperature();
        if (++_ticks % 2 == 1) SampleLoad();
        return new Reading(temp, _loadPct, _topProcess, _topPct, _name);
    }

    // ---------- temperature ----------

    private void Open()
    {
        Close();
        _nextRetry = DateTime.Now.AddSeconds(30);
        var e = new ENUMADAPTERS2();
        if (D3DKMTEnumAdapters2(ref e) != 0 || e.NumAdapters == 0) { Status = "no graphics adapters"; return; }
        int size = Marshal.SizeOf<ADAPTERINFO>();
        IntPtr buf = Marshal.AllocHGlobal(size * (int)e.NumAdapters);
        try
        {
            e.pAdapters = buf;
            if (D3DKMTEnumAdapters2(ref e) != 0) { Status = "adapter list failed"; return; }
            uint best = 0; int bestScore = -1; string bestName = ""; LUID bestLuid = default;
            for (int i = 0; i < e.NumAdapters; i++)
            {
                var a = Marshal.PtrToStructure<ADAPTERINFO>(buf + i * size);
                uint type = QueryUInt(a.hAdapter, KMTQAITYPE_ADAPTERTYPE) ?? 0;
                string name = QueryName(a.hAdapter) ?? "";
                // The discrete GPU: flagged hybrid-discrete by the kernel, else (no flag) not a software device
                // and not the CPU's integrated "Radeon(TM) Graphics" / "Intel(R) ... Graphics". Not chosen by
                // temperature: a powered-down discrete GPU reads 0 until it wakes.
                int score = (type & SoftwareDevice) != 0 || name.Length == 0 ? -1
                    : (type & HybridDiscrete) != 0 ? 3
                    : !name.EndsWith(" Graphics", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                if (score > bestScore) { bestScore = score; best = a.hAdapter; bestName = name; bestLuid = a.Luid; }
            }
            for (int i = 0; i < e.NumAdapters; i++)
            {
                var a = Marshal.PtrToStructure<ADAPTERINFO>(buf + i * size);
                if (a.hAdapter != best || bestScore < 0) { var c = new CLOSEADAPTER { hAdapter = a.hAdapter }; D3DKMTCloseAdapter(ref c); }
            }
            if (bestScore < 0) { Status = "no hardware graphics adapter"; return; }
            _handle = best;
            _name = bestName;
            _luidKey = $"luid_0x{(uint)bestLuid.High:X8}_0x{bestLuid.Low:X8}";
            Status = "ok";
            Log.Write($"GPU monitor: {bestName} ({_luidKey})");
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private float? ReadTemperature()
    {
        if (_handle == 0)
        {
            if (DateTime.Now >= _nextRetry) Open();
            if (_handle == 0) return null;
        }
        float? t = QueryTemperature(_handle);
        if (t == null && DateTime.Now >= _nextRetry) { Open(); t = _handle != 0 ? QueryTemperature(_handle) : null; } // driver reset: handles change
        return t is > 0 and < 150 ? t : null; // 0 = GPU powered down
    }

    private static float? QueryTemperature(uint handle)
    {
        IntPtr p = Marshal.AllocHGlobal(PerfDataSize);
        try
        {
            for (int i = 0; i < PerfDataSize; i++) Marshal.WriteByte(p, i, 0);
            var q = new QUERYADAPTERINFO { hAdapter = handle, Type = KMTQAITYPE_ADAPTERPERFDATA, pPrivateDriverData = p, PrivateDriverDataSize = PerfDataSize };
            if (D3DKMTQueryAdapterInfo(ref q) != 0) return null;
            return Marshal.ReadInt32(p, PerfTemperatureOffset) / 10f;
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    private static uint? QueryUInt(uint handle, int type)
    {
        IntPtr p = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(p, 0);
            var q = new QUERYADAPTERINFO { hAdapter = handle, Type = type, pPrivateDriverData = p, PrivateDriverDataSize = 4 };
            return D3DKMTQueryAdapterInfo(ref q) == 0 ? (uint)Marshal.ReadInt32(p) : null;
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    private static string? QueryName(uint handle)
    {
        const int size = 4 * 260 * 2;
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            var q = new QUERYADAPTERINFO { hAdapter = handle, Type = KMTQAITYPE_ADAPTERREGISTRYINFO, pPrivateDriverData = p, PrivateDriverDataSize = size };
            return D3DKMTQueryAdapterInfo(ref q) == 0 ? Marshal.PtrToStringUni(p) : null;
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    private void Close()
    {
        if (_handle == 0) return;
        var c = new CLOSEADAPTER { hAdapter = _handle };
        D3DKMTCloseAdapter(ref c);
        _handle = 0;
    }

    // ---------- load ----------

    private void SampleLoad()
    {
        if (_engines == null || _luidKey.Length == 0) return;
        try
        {
            var data = _engines.ReadCategory();
            if (!data.Contains("Utilization Percentage")) return;
            var byType = new Dictionary<string, float>();
            var byPid = new Dictionary<int, float>();
            var seen = new HashSet<string>();
            foreach (System.Collections.DictionaryEntry entry in data["Utilization Percentage"])
            {
                string inst = (string)entry.Key;
                if (!inst.Contains(_luidKey, StringComparison.OrdinalIgnoreCase)) continue;
                var sample = ((InstanceData)entry.Value!).Sample;
                seen.Add(inst);
                if (!_prev.TryGetValue(inst, out var before)) { _prev[inst] = sample; continue; }
                _prev[inst] = sample;
                float pct = CounterSample.Calculate(before, sample);
                if (pct <= 0) continue;
                // pid_1234_luid_0x..._phys_0_eng_3_engtype_Compute
                int typeAt = inst.LastIndexOf("engtype_", StringComparison.Ordinal);
                string type = typeAt >= 0 ? inst[(typeAt + 8)..] : "?";
                byType[type] = byType.GetValueOrDefault(type) + pct;
                if (inst.StartsWith("pid_", StringComparison.Ordinal) && int.TryParse(inst.AsSpan(4, inst.IndexOf('_', 4) - 4), out int pid))
                    byPid[pid] = byPid.GetValueOrDefault(pid) + pct;
            }
            foreach (var gone in _prev.Keys.Where(k => k.Contains(_luidKey, StringComparison.OrdinalIgnoreCase) && !seen.Contains(k)).ToList())
                _prev.Remove(gone);

            _loadPct = (int)Math.Clamp(Math.Round(byType.Count == 0 ? 0 : byType.Values.Max()), 0, 100);
            if (byPid.Count > 0)
            {
                var top = byPid.MaxBy(kv => kv.Value);
                _topPct = (int)Math.Clamp(Math.Round(top.Value), 0, 100);
                _topProcess = _topPct >= 5 ? ProcessName(top.Key) : null;
            }
            else { _topPct = 0; _topProcess = null; }
        }
        catch (Exception ex)
        {
            Status = "load counters failed: " + ex.Message;
        }
    }

    private string ProcessName(int pid)
    {
        if (_procNames.TryGetValue(pid, out var n)) return n;
        try { n = Process.GetProcessById(pid).ProcessName; } catch { n = $"pid {pid}"; }
        if (_procNames.Count > 200) _procNames.Clear();
        return _procNames[pid] = n;
    }

    public void Dispose() => Close();
}
