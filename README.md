# D-Helper

A small tray app for ASUS ROG / TUF laptops, built from the hardware protocol recovered from G-Helper 0.291 with REA
(static reverse engineering). Developed and tested on a **ROG Strix G513QY** (Ryzen 9 5980HX).

![D-Helper](docs/screenshot.png)

## What it does

| Feature | How | Works on G513QY |
|---|---|---|
| Performance mode (Silent / Balanced / Turbo) | ATKACPI device `0x00120075` | Yes |
| Battery charge limit (40–100 %) | ATKACPI device `0x00120057` | Yes |
| Keyboard backlight (Off / Low / Medium / High) | USB HID feature report `5A BA C5 C4 <level>` (ACPI `0x00050021` fallback) | Yes (HID, PID 0x1866) |
| Lighting effect (Static / Breathe / Color cycle / Rainbow / Strobe), colour, speed | USB HID output report `5D B3 …` + `5D B5` + `5D B4` | Yes |
| Light bar on/off while awake | USB HID `5D BD 01 <kb> <bar> <lid> <rear> FF` | Yes |
| CPU / GPU temperature, fan RPM | ATKACPI `0x00120094`, `0x00120097`, `0x00110013`, `0x00110014` | CPU temp + both fans; no GPU temperature on this model |
| GPU Eco / Standard | ATKACPI `0x00090020` (+ MUX `0x00090016`) | Not supported by this model's firmware, so the section is disabled |
| Game mode: undervolt, CPU temperature limit, fan boost, telemetry | Ryzen SMU through the PawnIO driver + ATKACPI fan curves | Yes (Cezanne CPUs only) |
| GPU temperature and load (any program) | Windows graphics kernel `D3DKMTQueryAdapterInfo` (Task Manager's source) + "GPU Engine" counters | Yes (RX 6800M) |
| Heat guard: max fans at 85 °C GPU, Silent at 92 °C, crash record | `HeatGuard.cs`, `blackbox.json` | Yes |
| Tray menu, start at sign-in, re-apply after sleep | `NotifyIcon`, Task Scheduler logon task, `SystemEvents.PowerModeChanged` | Yes |

Settings, a log and per-game CSV sessions are kept in `%APPDATA%\D-Helper\`.

## Heat guard and crash record

Protects the laptop from any program, not only games (added after a local AI model kept the GPU at full load and the
laptop went black twice, 2026-12-15):

* **Max fans** when the discrete GPU stays at or above `GpuHotC` (85 °C) for 5 s, or the CPU is within 3 °C of its
  limit under load. This ignores the fan-boost option: it is protection, not tuning.
* **Silent mode** (lowest CPU and GPU power limits) when the GPU stays at or above `GpuCriticalC` (92 °C) for 3 s, or
  is still hot after 2 minutes of max fans, with a tray warning. Nothing else changes the mode until it cools.
* After a minute of calm it steps back one stage at a time. Toggle it on the Performance tab; thresholds are in
  `config.json`.
* The desktop saver counts GPU load as well as CPU load.
* **Crash record:** the last 5 minutes of temperatures, loads, fans, mode and the busiest GPU program are kept in
  `blackbox.json`. If Windows logged an unexpected shutdown after the last record, D-Helper says at the next start
  what was going on and whether heat, the undervolt or a driver hang is the likely cause (`crash-reports.txt`).

## Dashboard

The window is a live dashboard (HTML in WebView2) that answers "is my laptop throttling right now?" at a glance:

* **Verdict:** *Full speed* (gold), *Fixing it* (amber), *Throttling* (red) or *Cool and quiet*, with the reason in plain words.
* **Temperature ring** against the CPU limit, plus tiles for effective CPU clock (with peak marker), SMU power, load and both fans.
* **2-minute chart** of temperature and clock, with throttling moments shaded red.
* **What D-Helper is doing:** a timeline of every automatic action. **How to fix it** cards appear when throttling persists,
  some with one-click fixes.

A tray balloon warns you if throttling starts while the window is hidden.

## Game mode: least power for 60+ FPS

There are no per-game settings. **Games are detected automatically**: any fullscreen foreground app that keeps
presenting frames (≥ 20 fps for 5 s; browsers, video players and other desktop apps are excluded). D-Helper
measures every game's frame rate itself from the graphics kernel's present events (ETW, recovered from G-Helper's
FPS monitor) and works towards **one global goal: stay above the target FPS (default 60) with as little power,
clock and fan noise as possible.**

The controller (`PowerGovernor.cs`) doesn't try to recognise menus, loading screens or what limits a game. It follows four rules:

1. **Full power is the default.** Less is a saving that has to keep proving itself.
2. **If a saving might be holding the game back, the power comes back first** (about 2 s), and the reason is worked out afterwards.
3. **Savings are measured**, against the power before them, and only count while the frame rate they were measured at holds.
4. **What was learned only chooses what to try next.** It can never delay rule 2.

One power budget drives the performance mode (Silent ≤ 45 W, Balanced ≤ 85 W, Turbo above, each with its own firmware fan
curve) and the CPU power cap. A budget that cost frames is avoided for 3 minutes, longer each time. If the target is out of
reach even at full power, it still saves whatever buys no frames. What was enough is remembered per game and tried first next time.
`Ctrl+Alt+L` gives full power at once and stops saving for 10 minutes.

### Claude

Claude runs the hardware while you play, through [Claude Code](https://claude.com/claude-code) on this PC, signed in with your own
Claude plan (`claude auth login`), so it counts toward that plan's usage limits. Nobody has to approve anything. It controls:

| Setting | Range |
|---|---|
| CPU power to test next | 25 W up to full power |
| CPU temperature limit | 75 °C up to your own limit |
| Silent / Balanced / Turbo, apart from CPU power | e.g. Turbo for the GPU with less CPU power |
| Fans | quiet, automatic or cool |
| Undervolt under load | your own value up to 0, never deeper |
| Pausing the power savings, and when to look again | up to 30 minutes; every 2–20 minutes |

Claude is woken shortly after the start, when something goes wrong (under target, firmware throttle, freezes, fans at maximum) and
when it asked to be; at most 30 requests per game by default. An answer takes seconds or more, so the second-by-second safety is local:

* `HardwarePilot.cs` measures every change for about 40 s against the frames before. Big losses are undone within seconds, smaller
  ones after measuring. A kept change goes when the game gets heavier, and is compared again now and then while the game is under target.
* Power goes through the governor above. Heat guard, firmware throttle ceiling and crash guard stay in charge whatever Claude says.
* What was kept is remembered per game. `Ctrl+Alt+L` or the **Change the hardware by itself** switch puts everything back.
* Graphics settings are only shown as tips. D-Helper never edits game files.
* Claude gets the laptop model, the game's name and the measurements. It has no tools: no files, commands or web access
  (`ClaudeAdvisor.cs`). That matters because D-Helper, and so what it starts, runs as administrator.
* `claude-actions.csv` in `%APPDATA%\D-Helper\` records every decision and its result.
* No internet, not signed in or out of usage: everything else works as before.

The mechanisms underneath:

1. Sets the CPU temperature limit (default 93 °C) and picks the mode from the power budget. ASUS firmware sometimes
   resets limits mid-game; D-Helper checks them every second and puts them back within 3 s.
2. Applies the **game undervolt** (Curve Optimizer all-core, default −40) **only in games that miss the target at full power
   with the CPU at its temperature limit, in Turbo, in the foreground, after 10 consecutive seconds at ≥ 60 % CPU load**, and removes it the moment load drops under
   40 %, the game goes to the background, holds its target again, leaves Turbo, or closes. A deep offset is only stable while every core
   stays busy: an earlier, looser rule (25 % load, or instantly on throttling) applied −40 in WoW at 26–58 % bursty load
   and crashed Windows within seconds. Light games and the desktop always use the safe offset (0).
3. **Fans first:** an aggressive fan curve kicks in 3 °C below the limit, or at once when throttling is detected.
4. **Throttle detection** every second: thermal limit, power limit, or the effective clock falling below 85 % of its
   recent peak under load. If it persists 15 s with undervolt and fan boost already on, D-Helper suggests next steps.
5. **Steady clocks (auto power cap), only for games whose frame rate can't be read:** if the CPU keeps hitting its limit even with the fans boosted, D-Helper lowers
   the CPU power limit ~6 % every 3 s until it sits just under the limit, giving a slightly lower but steady clock
   instead of boost-and-crash stutter. After 10 s with 5 °C of headroom it gives power back ~5 % at a time, and the
   original limits return when the game closes. (Tested: capping a 133 W draw to 80 W cut Tctl from 95 to 85 °C in 1 s.)
6. **Report lag — `Ctrl+Alt+L`, works in-game:** plays a short sound, records the moment (chart marker, timeline,
   `lag-reports.csv`), gives the game full power and says what the CPU and GPU were doing.
7. **Crash guard:** if Windows goes down while the undervolt is on, or CPU hardware errors (WHEA) are logged,
   the game undervolt is made 5 less aggressive automatically.
8. Logs a CSV of load, effective clock, temperature, power, power cap, lag marks, undervolt state and fan speed for each session.

The CPU temperature limit can be set from 75 to 100 °C (the Ryzen 9 5980HX's own maximum is 105 °C).

Undervolt and temperature-limit settings live in the CPU and reset at every reboot.
The SMU code only writes on AMD Cezanne (Ryzen 5000 mobile) CPUs; on anything else Game mode shows as unavailable.

## Requirements

* Windows 10/11 x64, the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) and the
  Microsoft Edge WebView2 Runtime (built into Windows 11)
* ASUS System Control Interface driver (provides `\\.\ATKACPI`; present if Armoury Crate or G-Helper works)
* [PawnIO](https://pawnio.eu/) driver for Game mode (G-Helper installs it). D-Helper runs as administrator because of it.

**Quit G-Helper and Armoury Crate before using D-Helper.** They write the same firmware settings and will override D-Helper's.

On the very first start, D-Helper only reads sensors and changes nothing. It applies a setting when you click it,
and from then on it re-applies your choices at start and after sleep (configurable under Options).

## Build

```powershell
git clone https://github.com/dlundh/D-Helper.git
cd D-Helper\src
dotnet publish -c Release -o ..\app -p:PublishSingleFile=true -p:DebugType=none
..\app\DHelper.exe
```

The build output in `app\` is `DHelper.exe` plus `RyzenSMU.bin`, which must stay next to the exe.

Optional shortcuts that start D-Helper through its sign-in task (no UAC prompt) with the D-Helper icon; pin the Start
menu one to the taskbar and it shares a button with the running window:

```powershell
Copy-Item src\DHelper.ico app\
.\tools\make-shortcut.ps1 -Path "$([Environment]::GetFolderPath('Desktop'))\D-Helper.lnk"
# all-users Start menu (run as administrator):
.\tools\make-shortcut.ps1 -Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\D-Helper.lnk"
```

### Tests

```powershell
dotnet run -c Release --project tests
```

Runs the power controller through situations from real sessions and 5000 random games, and fails if it ever holds a struggling
game back for longer than it should. Run it after every change to `PowerGovernor.cs`; `-v` shows each decision.

Start D-Helper before games that use EA anti-cheat: it blocks starting frame-rate tracing while the game runs.

## Layout

```
src/
  AsusAcpi.cs        ATKACPI DeviceIoControl wrapper (modes, battery, sensors, fan curves)
  AsusHid.cs         USB HID: keyboard backlight, Aura lighting and light bar (SetupAPI + hid.dll)
  RyzenSmu.cs        Ryzen SMU via PawnIO: undervolt, Tctl limit, power limits, PM-table telemetry
  GameController.cs  auto game detection, load-gated undervolt, fans, steady clocks, crash guard, CSV logging
  PowerGovernor.cs   how much power a game gets, every second (no hardware access, tested in tests/)
  ClaudeAdvisor.cs   asks Claude through Claude Code: requests, limits, checking the answers
  HardwarePilot.cs   carries out Claude's settings and undoes what costs frames (tested in tests/)
  SessionStats.cs    a session condensed to what Claude gets to see
  FpsMonitor.cs      per-process FPS and 1 % lows from DxgKrnl present events (ETW)
  CapLearner.cs      per-game memory: efficient budget and fastest steady power cap
  MainForm.cs        window, tray and WebView2 bridge (JSON messages to/from the dashboard)
  ui/index.html      the dashboard (embedded; opens standalone in a browser with sample data)
  AppConfig.cs       settings, start at sign-in (Task Scheduler), log
  RyzenSMU.bin       signed PawnIO RyzenSMU module (third-party, see below)
tests/               simulator and random games for PowerGovernor
docs/
  PROTOCOL.md        everything recovered from G-Helper, with REA evidence IDs and hardware test results
```

## Disclaimer

Undervolting and changing temperature limits can make a system unstable. Use at your own risk; this project is not
affiliated with ASUS, AMD or the G-Helper project.

## License and credits

D-Helper is licensed under the **GNU GPL v3.0** (see [LICENSE](LICENSE)).

* The hardware protocol was learned by statically analysing [G-Helper](https://github.com/seerge/g-helper)
  by seerge (GPL-3.0). D-Helper is a separate, much smaller implementation written from those findings.
* `src/RyzenSMU.bin` is the RyzenSMU module of the [PawnIO](https://pawnio.eu/) project
  ([PawnIO.Modules](https://github.com/namazso/PawnIO.Modules)), redistributed unmodified as bundled in G-Helper 0.291.
  It remains under its own license.
