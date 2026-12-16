# CLAUDE.md

Always-on-top, click-through resource overlay for Windows (CPU, RAM, GPU, VRAM, total memory). See README.md for what each number means.

## Layout

- `src/ResourceOverlay.cs` — the entire program: P/Invoke declarations (`Native`), data collection (`Sampler`), text formatting (`Lines`), registry settings (`Settings`), the window (`OverlayForm`) and `Main`.
- `src/app.manifest` — per-monitor DPI awareness.
- `build.ps1` — compiles to `bin/ResourceOverlay.exe` (git-ignored). It stops a running overlay first because the exe is locked while running.

## Build and check

```powershell
.\build.ps1                                        # must finish with no errors or warnings
.\bin\ResourceOverlay.exe --dump out.txt 3          # sample for 3 s, write raw values + displayed lines
```

There are no unit tests. Verify changes with `--dump` and by comparing against Task Manager → Performance, or against `Get-Counter '\GPU Adapter Memory(*)\*'` and `Get-Counter '\GPU Engine(*)\Utilization Percentage'`. Use `Format-List` or explicit formatting; `Format-Table` truncates the large byte values.

## Constraints

- **C# 5 only.** The compiler is `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`, which ships with Windows. No string interpolation, `?.`, `nameof`, expression-bodied members, `out var` or tuples. No NuGet packages; nothing that needs a .NET SDK.
- **64-bit only.** The DXGI and PDH struct offsets in `Sampler` are hard-coded for x64 (`/platform:x64`).
- **Locale-independent counters.** Windows may be in any language, and localized counter paths fail on non-English systems. Use `PdhAddEnglishCounterW` for every PDH counter, and Win32 APIs (`GlobalMemoryStatusEx`, `GetSystemTimes`) where they exist.
- **GPU %.** Per-engine utilization is summed across processes, the busiest engine is shown, and the result is clamped to 100. Individual counter instances can exceed 100%.
- **Adapter choice.** DXGI adapter with the most dedicated memory, software adapters skipped. Counters are filtered by that adapter's LUID, which can change between boots, so it is looked up at every start.
- **TOT.** `RAM used + dedicated GPU used` over `max(installed RAM, visible RAM + dedicated limit)`. Never add shared GPU memory: it is already inside RAM used.
- **Window.** Extended styles layered | transparent (click-through) | no-activate | tool window | topmost, and topmost is re-asserted every tick. The only user interaction is the tray menu; keep it that way so the overlay never steals clicks or focus.
- **Settings.** Stored in `HKCU\Software\ResourceOverlay` (corner) and `HKCU\...\CurrentVersion\Run` (autostart). Corner index: 0 top right, 1 top left, 2 bottom right (default), 3 bottom left.
- **Footprint.** Keep it at about 45 MB of RAM and well under 1% CPU at one sample per second.
