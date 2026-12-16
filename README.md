# ResourceOverlay

A tiny always-on-top resource readout for Windows, like an FPS counter for your whole PC. It floats in a screen corner (by default bottom right, just above the taskbar clock), ignores the mouse, and refreshes once per second.

```
CPU  23%
RAM  93.6/111.6G 84%
GPU  77%
VRAM 49.4/105.1G 47%
TOT  108.8/128G 85%
```

Values turn yellow at 80% and red at 90%.

- One small `.exe`, about 45 MB of RAM and negligible CPU.
- Nothing to install: it builds with the C# compiler that already ships with Windows.
- Works on any language version of Windows (it reads English counter names).
- Built with integrated GPUs that share system RAM in mind (AMD Ryzen AI Max / Strix Halo, other APUs), but works with discrete NVIDIA, AMD and Intel cards too.

## What each line means

| Line | Meaning |
|---|---|
| CPU | Total processor utility, the same figure Task Manager shows |
| RAM | RAM in use / RAM visible to Windows |
| GPU | Load of the busiest GPU engine, with all processes added up, capped at 100% |
| VRAM | Dedicated + shared GPU memory in use / dedicated + shared limits reported by the driver |
| TOT | All memory in use (RAM + dedicated GPU memory) / all memory in the machine |

**Why RAM may show less than you installed.** With an integrated GPU, part of the RAM is reserved as the GPU's dedicated memory (set in the BIOS or the GPU driver). Windows can't use that part as RAM, so a 128 GB machine with 16 GB reserved shows about 111.6 GB.

**Why TOT doesn't add shared GPU memory.** Shared GPU memory is ordinary RAM and is already counted in "RAM in use". Adding it again would count it twice.

**What TOT's total is.** With an integrated GPU it's the RAM physically installed. With a discrete GPU it's visible RAM plus the card's VRAM.

The GPU shown is the one with the most dedicated memory. On a laptop with both an integrated and a discrete GPU, that is normally the discrete one.

## Requirements

- Windows 10 or 11, 64-bit
- .NET Framework 4.x, which every Windows 10/11 installation already has

## Install

1. Download or clone this repository.
2. In PowerShell, from the repository folder:

   ```powershell
   .\build.ps1
   .\bin\ResourceOverlay.exe
   ```

   If PowerShell refuses to run the script, run this once and try again:

   ```powershell
   Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
   ```

3. Right-click the tray icon (three small bars) and tick **Start with Windows** if you want it at every login.

## Controls

The overlay ignores the mouse; clicks go to whatever is underneath. Everything is in the tray icon's right-click menu:

- **Position** — pick a screen corner (remembered). The default is bottom right, just above the taskbar clock
- **Start with Windows** — toggle autostart at login
- **Exit**

## Command line

- `--dump <file> [seconds]` samples for the given time (default 1 s), writes the raw values to a file and exits. Useful for comparing against Task Manager or for bug reports.
- `--autostart on|off` sets autostart and exits

## Limits

- It doesn't draw over exclusive-fullscreen games; borderless fullscreen works.
- In a top corner it covers part of a maximized window's title bar. Clicks still pass through.
- Autostart stores the exe's current path. If you move the folder, toggle **Start with Windows** off and on again.
- It always shows on the primary monitor.

## Uninstall

Untick **Start with Windows**, choose **Exit**, and delete the folder. The remembered corner is stored at `HKCU\Software\ResourceOverlay`; delete that key too if you want nothing left behind.

## License

MIT — see [LICENSE](LICENSE).
