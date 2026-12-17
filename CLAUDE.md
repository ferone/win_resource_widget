# CLAUDE.md

Always-on-top, click-through resource overlay for Windows (CPU, RAM, GPU, VRAM, total memory). See README.md for what each number means.

## Layout

- `src/ResourceOverlay.cs` — the entire program: P/Invoke declarations (`Native`), data collection (`Sampler`), text formatting (`Lines`), registry settings (`Settings`), the window (`OverlayForm`) and `Main`. The memory-by-app list: `ProcessMonitor` (scan, grouping, labels), `Names` (process kinds and friendly names), `ProcessText` (another process's command line and working directory), `Probes`/`Http`/`Json` (asking local servers what they are), `Panel` (the rows shown) and `ToggleForm` (the **+** button).
- `src/app.manifest` — per-monitor DPI awareness.
- `build.ps1` — compiles to `bin/ResourceOverlay.exe` (git-ignored). It stops a running overlay first because the exe is locked while running.

## Build and check

```powershell
.\build.ps1                                        # must finish with no errors or warnings
.\bin\ResourceOverlay.exe --dump out.txt 3          # sample for 3 s, write raw values + displayed lines + per-process table
```

There are no unit tests. Verify changes with `--dump` and by comparing against Task Manager → Performance, or against `Get-Counter '\GPU Adapter Memory(*)\*'` and `Get-Counter '\GPU Engine(*)\Utilization Percentage'`. Use `Format-List` or explicit formatting; `Format-Table` truncates the large byte values. For the list, compare the dump's per-process rows with `Get-Process` (WorkingSet64, PrivateMemorySize64) and `Get-Counter '\GPU Process Memory(*)\*'`. The remainder row is a residual, so check it against the dump's `remainder` line, which prints Windows' kernel-pool, driver, system-cache and modified-list counters next to it (they should be within a GB or two). On a non-English Windows, `Get-Counter` needs localized paths; the dump itself doesn't. `--dump` probes local servers synchronously, so its labels are final; the overlay shows them a refresh later.

## Constraints

- **C# 5 only.** The compiler is `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`, which ships with Windows. No string interpolation, `?.`, `nameof`, expression-bodied members, `out var` or tuples. No NuGet packages; nothing that needs a .NET SDK.
- **64-bit only.** The DXGI and PDH struct offsets in `Sampler`, and the `SYSTEM_PROCESS_INFORMATION`, PEB, process-parameters and TCP-table offsets in `ProcessMonitor`/`ProcessText`, are hard-coded for x64 (`/platform:x64`).
- **Locale-independent counters.** Windows may be in any language, and localized counter paths fail on non-English systems. Use `PdhAddEnglishCounterW` for every PDH counter, and Win32 APIs (`GlobalMemoryStatusEx`, `GetSystemTimes`) where they exist.
- **CPU %.** Busy time from `GetSystemTimes`, which is what Task Manager shows. Not `% Processor Utility`: it is scaled by clock speed, so on a boosting CPU it passes 100% at about 65% busy (checked against Task Manager: 68–74% shown, utility 102–109%, busy time 66–71%).
- **GPU %.** Per-engine utilization is summed across processes, the busiest engine is shown, and the result is clamped to 100. Individual counter instances can exceed 100%.
- **Adapter choice.** DXGI adapter with the most dedicated memory, software adapters skipped. Counters are filtered by that adapter's LUID. It changes between boots and when the GPU driver is updated or reset (Windows Update does this), so it is looked up at every start and again whenever no `GPU Adapter Memory` instance matches it (after 3 s, then once a minute). `ProcessMonitor` takes the Sampler's current LUID at every refresh.
- **TOT.** `RAM used + dedicated GPU used` over `max(installed RAM, visible RAM + dedicated limit)`. Never add shared GPU memory: it is already inside RAM used.
- **Window.** Extended styles layered | transparent (click-through) | no-activate | tool window | topmost, and topmost is re-asserted every tick. The overlay window itself never takes clicks. The only clickable surfaces are the tray menu and `ToggleForm`, a separate line-height square owned by the overlay, on the right end of the CPU line: no-activate | tool window | topmost, not transparent, and it answers `WM_MOUSEACTIVATE` with `MA_NOACTIVATE`. Don't add other clickable areas: everything else must pass clicks through and never take focus.
- **Layout when open.** The five lines keep their screen position. The list opens toward the middle of the screen (upward in the bottom corners) and the window widens toward the middle. The list has a fixed number of lines (`Panel.Lines`), so the window doesn't jump.
- **Memory by app.** Collected only while the list is open (every 2 s); closing it disposes `ProcessMonitor`. One `NtQuerySystemInformation(SystemProcessInformation)` per refresh. GPU memory per process comes from `\GPU Process Memory(*)\Dedicated Usage` and `Shared Usage`, filtered by our LUID. No WMI.
- **RAM per app** = private working set + shareable working set beyond 256 MB per process (mapped model files count; shared DLLs don't). Shared GPU memory is RAM but outside every working set, so the remainder row is `RAM used − Σ app RAM − Σ shared GPU`. Per-process dedicated GPU memory can sum to more than the adapter's (dwm), so the GPU remainder is floored at 0.
- **Grouping.** A child joins its parent's app if the parent is Claude Code or a model server, has the same exe, or the child is a runtime or helper (node, python, conhost, webview). Shells pass a child up only to another shell or a sticky parent, so programs started from a terminal are their own app. A parent that started after the child is a reused PID and is ignored. Rows with the same label merge.
- **Naming and probes.** Command lines and working directories are read only for runtimes, shells, Claude Code and model servers, once per process. Services of other users can't be opened without elevation; they are named through their listening ports. Probes: `127.0.0.1`/`[::1]` only, GET only, no redirects, 1 s timeouts, on the thread pool, at most 4 ports per app, only for apps of 1 GB or more that need a name (plus all Ollama and model-server processes). Model lists are polled every 10 s; other results are kept while the process lives. Don't put command lines in `--dump`: they can hold secrets.
- **Settings.** Stored in `HKCU\Software\ResourceOverlay` (corner) and `HKCU\...\CurrentVersion\Run` (autostart). Corner index: 0 top right, 1 top left, 2 bottom right (default), 3 bottom left. Whether the list is open is not remembered.
- **Footprint.** Keep it at about 45 MB of RAM and well under 1% CPU at one sample per second.
