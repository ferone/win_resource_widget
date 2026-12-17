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

- One small `.exe`, about 45 MB of RAM (about 51 MB once the memory-by-app list has been opened) and negligible CPU.
- Nothing to install: it builds with the C# compiler that already ships with Windows.
- Works on any language version of Windows (it reads English counter names).
- Built with integrated GPUs that share system RAM in mind (AMD Ryzen AI Max / Strix Halo, other APUs), but works with discrete NVIDIA, AMD and Intel cards too.

## What each line means

| Line | Meaning |
|---|---|
| CPU | Share of time the processors were busy, the same figure Task Manager shows |
| RAM | RAM in use / RAM visible to Windows |
| GPU | Load of the busiest GPU engine, with all processes added up, capped at 100% |
| VRAM | Dedicated + shared GPU memory in use / dedicated + shared limits reported by the driver |
| TOT | All memory in use (RAM + dedicated GPU memory) / all memory in the machine |

**Why RAM may show less than you installed.** With an integrated GPU, part of the RAM is reserved as the GPU's dedicated memory (set in the BIOS or the GPU driver). Windows can't use that part as RAM, so a 128 GB machine with 16 GB reserved shows about 111.6 GB.

**Why TOT doesn't add shared GPU memory.** Shared GPU memory is ordinary RAM and is already counted in "RAM in use". Adding it again would count it twice.

**What TOT's total is.** With an integrated GPU it's the RAM physically installed. With a discrete GPU it's visible RAM plus the card's VRAM.

The GPU shown is the one with the most dedicated memory. On a laptop with both an integrated and a discrete GPU, that is normally the discrete one.

## Memory by app

Click the small **+** on the CPU line (or tick **Show memory by app** in the tray menu) to see what is using the memory, one line per app:

```
Memory by app                       RAM    GPU
ComfyUI                           42.8G  43.5G
Ollama · qwen3:32b                 1.2G  19.6G
Node · my-web-app                  8.8G      -
Claude Code · win_resource_widget  1.1G      -
Google Chrome                      1.0G   1.3G
...
Other (186 processes)              2.6G   1.2G
Kernel, drivers & cache            8.4G      -
```

Click **−** to close it. The list refreshes every 2 seconds and nothing is collected while it is closed.

**What counts as one app.** A program together with everything it started: Claude Code with its shells, Node and MCP servers; Chrome with all its tabs; a model server with its workers. Programs started from a terminal are their own app.

**How apps are named**, most specific first:

- **Local AI servers** are asked what they are running, over `127.0.0.1` only: Ollama lists its loaded models (one line per model, its memory split by the sizes Ollama reports), LM Studio its loaded model, llama.cpp and other OpenAI-style servers their model, ComfyUI identifies itself. A server started with `-m model.gguf` is named after the file.
- **Claude Code** is named after the folder it was started in.
- **Node, Python and other runtimes** are named after their folder (or the folder holding their venv, or their script).
- **Windows** processes are one line, except the desktop compositor (`dwm`), which often holds several GB of GPU memory.
- **Everything else** uses the program's own description, such as "Google Chrome".

Exact: model names and folder names. Best guesses: names from a port number (8188 ComfyUI, 11434 Ollama, 1234 LM Studio) for services that didn't answer.

**What the columns mean.**

- **RAM** is the app's private working set (Task Manager's "Memory" column), plus big shared mappings over 256 MB per process, such as model files a server maps into memory. The shared libraries every program loads are left out, because they would be counted many times.
- **GPU** is dedicated + shared GPU memory, the same figures as Task Manager → Details. Shared GPU memory is ordinary RAM, but it isn't part of any process's working set, so it shows only here.
- **Kernel, drivers & cache** is RAM in use that no process accounts for: RAM used − every app's RAM − all shared GPU memory.
- Dedicated GPU memory per process can add up to more than the VRAM line, because Windows counts some of it in more than one process.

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

The overlay ignores the mouse; clicks go to whatever is underneath. The one exception is the small **+** / **−** button on the CPU line, which opens and closes the memory-by-app list without taking focus from the window you're in. Everything else is in the tray icon's right-click menu:

- **Show memory by app** — same as the **+** button
- **Position** — pick a screen corner (remembered). The default is bottom right, just above the taskbar clock
- **Start with Windows** — toggle autostart at login
- **Exit**

## Command line

- `--dump <file> [seconds]` samples for the given time (default 1 s), writes the raw values to a file and exits. Useful for comparing against Task Manager or for bug reports. It also lists every process with its memory, listening ports and the app it was counted in, and the memory-by-app list as displayed. Process names, folder names and model names appear in it; command lines don't.
- `--autostart on|off` sets autostart and exits

## Limits

- It doesn't draw over exclusive-fullscreen games; borderless fullscreen works.
- In a top corner it covers part of a maximized window's title bar. Clicks still pass through.
- Autostart stores the exe's current path. If you move the folder, toggle **Start with Windows** off and on again.
- It always shows on the primary monitor.
- Without administrator rights it can't read the details of services that run as another user (for example a model server started by a scheduled task). Those are named by asking their web port, by a known port number, or else shown as "python (service)" and similar.
- With several Ollama models loaded, the split between them follows Ollama's own size estimates, not a measurement.

## Uninstall

Untick **Start with Windows**, choose **Exit**, and delete the folder. The remembered corner is stored at `HKCU\Software\ResourceOverlay`; delete that key too if you want nothing left behind.

## License

MIT — see [LICENSE](LICENSE).
